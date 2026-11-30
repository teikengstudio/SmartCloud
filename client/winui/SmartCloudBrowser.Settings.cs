// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SmartCloud.Client;

namespace SmartCloud.Desktop
{
    public sealed partial class SmartCloudBrowser
    {
        private async Task<ContentDialogResult> ShowDialogAsync(string title, UIElement content, string save, string? secondary = null,
            string close = "Cancel", Action<ContentDialogButtonClickEventArgs>? validate = null,
            ContentDialogButton defaultButton = ContentDialogButton.Primary)
        {
            if (_dialog is not null || _closed || XamlRoot is not { } root)
                return ContentDialogResult.None;
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = ActualTheme,
                Title = L(title),
                Content = content,
                PrimaryButtonText = L(save),
                SecondaryButtonText = secondary is null ? string.Empty : L(secondary),
                CloseButtonText = L(close),
                DefaultButton = defaultButton,
            };
            if (validate is not null) dialog.PrimaryButtonClick += (_, args) => validate(args);
            _dialog = dialog;
            try
            {
                return await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                _connection?.Record("Dialog", ex);
                if (!_closed)
                    ShowNotice("SmartCloudOperationFailed");
                return ContentDialogResult.None;
            }
            finally
            {
                _dialog = null;
            }
        }

        private async void Settings_Click(object sender, RoutedEventArgs e)
        {
            var original = _connection;
            var version = _workspace.SettingsVersion;
            var endpoint = new TextBox { Header = L("SmartCloudEndpoint"), Text = original?.Endpoint.AbsoluteUri ?? string.Empty };
            var legacy = new CheckBox { Content = L("SmartCloudLegacyHttp"), IsChecked = original?.AllowLegacyHttp == true };
            var ftp = new CheckBox { Content = L("SmartCloudPlainFtp"), IsChecked = _workspace.AllowPlainFtp };
            var ready = new CheckBox { Content = L("SmartCloudKeepReady"), IsChecked = _workspace.KeepReady };
            endpoint.TextChanged += (_, _) =>
            {
                legacy.IsChecked = false;
                ftp.IsChecked = false;
            };
            var preferences = DesktopPreferences.Shared;
            var startingOptions = preferences.Current;
            var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = true };
            void ShowSettingsError(string message)
            {
                error.Message = L(message);
                error.IsOpen = true;
            }
            var extra = new ExtraSettings(startingOptions, WindowHandle, ShowSettingsError);
            var buildVersion = typeof(SmartCloudBrowser).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            var about = new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Inlines =
                {
                    new Run { Text = $"SmartCloud v{buildVersion}" },
                    new LineBreak(),
                    new Run { Text = "© SmartCloud contributors" },
                    new LineBreak(),
                    new Run { Text = "AGPL-3.0-or-later · 不提供担保 · " },
                    new Hyperlink
                    {
                        NavigateUri = new Uri("https://github.com/teikengstudio/SmartCloud/blob/main/LICENSE"),
                        Inlines = { new Run { Text = "许可证" } },
                    },
                },
            };
            var form = new StackPanel { Spacing = 8, Children = { endpoint, legacy, ftp, ready, extra.Content, about } };
            var scroll = new ScrollViewer { Content = form, MaxHeight = Math.Clamp((XamlRoot?.Size.Height ?? 620) - 210, 180, 650), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var content = new StackPanel { Spacing = 6, Children = { error, scroll } };
            DesktopOptions? next = null;
            Uri? address = null;
            var result = await ShowDialogAsync("Settings", content, "Save", "SmartCloudQuit", validate: args =>
            {
                address = null;
                if (!string.IsNullOrWhiteSpace(endpoint.Text) && !SmartCloudWorkspace.TryEndpoint(endpoint.Text, legacy.IsChecked == true, out address))
                {
                    args.Cancel = true;
                    ShowSettingsError("SmartCloudInvalidEndpoint");
                    return;
                }
                try { next = extra.Read(startingOptions); }
                catch (ArgumentException ex)
                {
                    args.Cancel = true;
                    ShowSettingsError(ex.Message);
                }
            });
            if (_closed || result == ContentDialogResult.None)
                return;
            try
            {
                if (result == ContentDialogResult.Secondary)
                {
                    DesktopApp.Instance.Quit();
                    return;
                }
                if (version != _workspace.SettingsVersion || preferences.Current != startingOptions)
                {
                    ShowNotice("SmartCloudSettingsChanged");
                    return;
                }
                if (next is null) return;
                _workspace.Apply(address, legacy.IsChecked == true, ready.IsChecked == true, ftp.IsChecked == true);
                preferences.Update(_ => next);
            }
            catch (Exception ex)
            {
                original?.Record("Save settings", ex);
                if (!_closed)
                    ShowNotice("SmartCloudSettingsFailed");
            }
        }

        private async void Enroll_Click(object sender, RoutedEventArgs e) => await EnrollAsync();

        private async Task EnrollAsync(string? defaultSubject = null)
        {
            if (_connection is not { } connection)
                return;
            var login = new TextBox { Header = L("SmartCloudLoginName") };
            var password = new PasswordBox { Header = L("Password"), PasswordRevealMode = PasswordRevealMode.Peek };
            var subject = new TextBox { Header = L("SmartCloudSubject"), Text = defaultSubject ?? string.Empty };
            var save = new CheckBox { Content = L("SmartCloudSaveAccount") };
            var form = new StackPanel { Spacing = 8, Children = { login, password, subject, save } };
            var result = await ShowDialogAsync("SmartCloudEnroll", form, "SmartCloudLogin");
            var secret = password.Password;
            password.Password = string.Empty;
            if (result != ContentDialogResult.Primary || _closed || connection != _connection)
                return;
            var loginName = login.Text.Trim();
            var subjectName = subject.Text.Trim();
            var saveAccount = save.IsChecked == true;
            if (loginName.Length == 0 || secret.Length == 0)
            {
                ShowNotice("SmartCloudCredentialsRequired");
                return;
            }
            await RunAsync(connection, "Enroll account", async ct =>
            {
                var account = await connection.Catalog.EnrollAsync(loginName, secret, subjectName, saveAccount, ct).ConfigureAwait(false);
                await connection.ReadDrivesAsync(account.Id, ct).ConfigureAwait(false);
            }, _lifetime.Token, error: "SmartCloudLoginFailed");
        }

        private async Task EditAccountAsync(SmartCloudConnection connection, CloudAccount account, bool credentials)
        {
            var text = new TextBox
            {
                Header = L(credentials ? "SmartCloudLoginName" : "SmartCloudSubject"),
                Text = credentials ? account.LoginName : account.Subject ?? string.Empty,
            };
            var password = new PasswordBox { Header = L("SmartCloudNewPassword"), PasswordRevealMode = PasswordRevealMode.Peek };
            var form = new StackPanel { Spacing = 8, Children = { text } };
            if (credentials)
                form.Children.Add(password);
            var result = await ShowDialogAsync(credentials ? "SmartCloudEditCredentials" : "SmartCloudEditSubject", form, "Save");
            var secret = password.Password;
            password.Password = string.Empty;
            if (result != ContentDialogResult.Primary || _closed || connection != _connection)
                return;
            var value = text.Text.Trim();
            if (credentials && (value.Length == 0 || (secret.Length == 0 && value != account.LoginName)))
            {
                ShowNotice("SmartCloudCredentialsRequired");
                return;
            }
            if (credentials && secret.Length == 0)
                return;
            await RunAsync(connection, "Edit account", async ct =>
            {
                if (credentials)
                {
                    var latestSubject = connection.Catalog.Accounts.FirstOrDefault(a => a.Id == account.Id)?.Subject;
                    await connection.Catalog.EditAsync(account.Id, secret, latestSubject, ct, value).ConfigureAwait(false);
                    connection.InvalidateDrives(account.Id);
                    await connection.ReadDrivesAsync(account.Id, ct).ConfigureAwait(false);
                }
                else
                    await connection.Catalog.EditAsync(account.Id, null, value, ct).ConfigureAwait(false);
            }, _lifetime.Token);
        }

        private void HomeRow_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
        {
            if (!e.Handled && sender is FrameworkElement { DataContext: SmartCloudRow row } target)
                ShowHomeRowMenu(target, row, e);
        }

        private void ShowHomeRowMenu(FrameworkElement target, SmartCloudRow row, ContextRequestedEventArgs e)
        {
            if (_closed || _connection is not { } connection)
                return;
            var menu = new MenuFlyout();
            AddOpenRowCommands(menu, row);
            AddMenu(menu, IsQuickAccessPinned(row) ? "从快速访问取消固定" : "固定到快速访问", Symbol.Pin, () => ToggleQuickAccessAsync(row), CanPinQuickAccess(row));
            AddMenu(menu, "属性", Symbol.Document, () => ShowPropertiesAsync(row));
            if (row.AccountId is { } id && connection.Catalog.Accounts.FirstOrDefault(a => a.Id == id) is { } account)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                AddMenu(menu, "SmartCloudEditCredentials", Symbol.Edit, () => EditAccountAsync(connection, account, true));
                AddMenu(menu, "SmartCloudEditSubject", Symbol.Edit, () => EditAccountAsync(connection, account, false));
                AddMenu(menu, "SmartCloudRemoveAccount", Symbol.Remove, () => RemoveAccountAsync(connection, id));
            }
            ShowMenu(menu, target, e);
        }

        private void HomeSurface_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
        {
            if (_closed || e.Handled || sender is not FrameworkElement surface)
                return;
            var target = ContextTarget(surface, e);
            if (target is SelectorItem { Content: SmartCloudRow row } item)
            {
                ShowHomeRowMenu(item, row, e);
                return;
            }
            if (target != surface)
                return;

            var menu = new MenuFlyout();
            AddMenu(menu, "Refresh", Symbol.Refresh, RefreshAsync, enabled: _connection is not null, shortcut: "F5");
            AddMenu(menu, "SmartCloudEnroll", Symbol.AddFriend, () => EnrollAsync(), enabled: _connection is not null);
            AddMenu(menu, "SmartCloudNewWindow", Symbol.NewWindow, () =>
            {
                NewWindow();
                return Task.CompletedTask;
            }, shortcut: "Ctrl+N");
            ShowMenu(menu, surface, e);
        }

        private void AddOpenRowCommands(MenuFlyout menu, SmartCloudRow row)
        {
            AddMenu(menu, row.IsFile ? "预览" : "Open", row.IsFile ? Symbol.Preview : Symbol.OpenFile, () => OpenRowAsync(row));
            if (row.IsFolder)
                AddMenu(menu, "OpenInNewWindow", Symbol.NewWindow, () => OpenRowInNewWindowAsync(row));
            if (row.Folder is not null || row.Entry is not null)
                AddMenu(menu, "复制路径", Symbol.Link, () => CopyCloudPathAsync(row), CanonicalPath(row) is not null);
        }

        private async Task OpenRowInNewWindowAsync(SmartCloudRow row)
        {
            if (_connection is { } connection && await ResolveRowTrailAsync(row) is { } trail)
            {
                NewWindow(connection, trail);
                if (trail[^1].Folder is { } folder)
                    NoteRecent(folder, trail, null);
            }
        }

        private void NewWindow(SmartCloudConnection? connection, SmartCloudCrumb[]? trail)
        {
            try
            {
                DesktopApp.Instance.OpenWindow(connection, trail);
            }
            catch (Exception ex)
            {
                connection?.Record("New window", ex);
                ShowNotice("SmartCloudOperationFailed");
            }
        }

        private static UIElement? ContextTarget(UIElement surface, ContextRequestedEventArgs e)
        {
            // Keyboard context requests may start on the item container instead of its template content.
            for (var element = e.OriginalSource as UIElement; element is not null; element = VisualTreeHelper.GetParent(element) as UIElement)
                if (element == surface || element is SelectorItem or ButtonBase or ScrollBar or TextBlock)
                    return element;
            return null;
        }

        private async Task RemoveAccountAsync(SmartCloudConnection connection, Guid id)
        {
            if (await RunAsync(connection, "Remove account", ct =>
            {
                ct.ThrowIfCancellationRequested();
                connection.Catalog.Remove(id);
                connection.InvalidateDrives(id);
                LessonFiles.Forget(id);
                return Task.CompletedTask;
            }, _lifetime.Token) && connection == _connection)
                ApplyConnectionData();
        }

        private void AddMenu(MenuFlyout menu, string key, Symbol icon, Func<Task> action, bool enabled = true, string shortcut = "")
        {
            var item = new MenuFlyoutItem
            {
                Text = L(key),
                Icon = new SymbolIcon { Symbol = icon },
                IsEnabled = enabled,
                KeyboardAcceleratorTextOverride = shortcut,
            };
            var navigation = _navigation;
            item.Click += async (_, _) =>
            {
                if (!_closed && navigation == _navigation)
                    await action();
            };
            menu.Items.Add(item);
        }

        private static void ShowMenu(MenuFlyout menu, FrameworkElement target, ContextRequestedEventArgs e)
        {
            e.Handled = true;
            var options = new FlyoutShowOptions();
            if (e.TryGetPosition(target, out var point))
                options.Position = point;
            menu.ShowAt(target, options);
        }
    }
}
