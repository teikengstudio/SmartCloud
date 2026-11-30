using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using SmartCloud.Client;
using Windows.Graphics;

namespace SmartCloud.Desktop;

internal sealed class QuickLessonWindow : Window
{
    private const int FileCount = 5;
    private const int ProgramColumns = DesktopOptions.DefaultQuickProgramSlots;
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string LaunchingLabel = "启动中...";
    private const long AutoCloseMilliseconds = 3000;
    private static readonly SubclassProc WindowCommands = HandleWindowCommand;
    private readonly Guid _accountId;
    private readonly string _subject;
    private readonly Func<LessonFile, IProgress<(long Received, long? Total)>, Task> _open;
    private readonly Action<QuickLessonWindow> _closeWindow;
    private readonly Grid _latest = Columns(FileCount * 2);
    private readonly Grid _recent = Columns(FileCount * 2);
    private readonly Grid _programs = Columns(ProgramColumns * 2);
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly Button _usb = new() { IsEnabled = false };
    private readonly TextBlock _usbText = new() { Text = "打开U盘（未插入）" };
    private readonly Image _usbImage = AssetIcon("QuickUsb.svg");
    private readonly Dictionary<(CloudFolder Folder, long Id), FileOpen> _opening = [];
    private readonly HashSet<(string Target, string Arguments)> _launching = [];
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _closeTimer;
    private long _closeDeadline;
    private MenuFlyout? _openUsbMenu;
    private DesktopOptions? _programOptions;
    private UsbDrive[] _drives = [];
    private bool _closed, _checkingDrives;

    internal QuickLessonWindow(string subject, CloudAccount account,
        Func<LessonFile, IProgress<(long Received, long? Total)>, Task> open, Action openDrive, Action<QuickLessonWindow> closeWindow)
    {
        _subject = subject.Trim();
        _accountId = account.Id;
        _open = open;
        _closeWindow = closeWindow;
        Title = _subject.Length == 0 ? "快速上课" : $"快速上课·{_subject}";
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        SetWindowSubclass(WinRT.Interop.WindowNative.GetWindowHandle(this), WindowCommands, 1, 0);

        var body = new StackPanel { Padding = new Thickness(20), Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(Heading(Title, 24, AutomationHeadingLevel.Level1));
        body.Children.Add(FileSection("最新课件", "暂无最新课件", _latest));
        body.Children.Add(FileSection("最近打开", "暂无打开记录", _recent));
        var openCloud = (Button)XamlReader.Load($$"""
            <Button xmlns='{{XamlNamespace}}' Content='打开我的云盘' Style='{StaticResource AccentButtonStyle}'
                    MinWidth='164' MinHeight='46' FontSize='16' FontWeight='SemiBold' />
            """);
        openCloud.Click += (_, _) => { openDrive(); CloseNow(); };
        var close = Command("关闭窗口", CloseNow);
        close.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { openCloud, close },
        });
        body.Children.Add(Section("软件快捷启动", _programs));
        _usbImage.Opacity = 0.4;
        _usb.Content = Inline(_usbImage, _usbText);
        AutomationProperties.SetName(_usb, _usbText.Text);
        _usb.Click += (_, _) => { if (_drives.Length == 1) LaunchDrive(_drives[0]); };
        var hideText = new TextBlock { Text = "永远不再展示本窗口" };
        var hide = new Button { Content = Inline(AssetIcon("QuickHide.svg"), hideText), IsEnabled = _subject.Length != 0 };
        AutomationProperties.SetName(hide, hideText.Text);
        ToolTipService.SetToolTip(hide, $"仅对当前科目（{_subject}）生效，可在设置中恢复");
        hide.Click += (_, _) => HideSubject();
        body.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _usb, hide },
        });
        _error.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(_error);

        var root = (Grid)XamlReader.Load($"<Grid xmlns='{XamlNamespace}' Background='{{ThemeResource ApplicationPageBackgroundThemeBrush}}' />");
        root.Children.Add(new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Center
        });
        Content = root;
        SizeWindow();
        RefreshFiles();
        RefreshPrograms();

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += Poll;
        _closeTimer = DispatcherQueue.CreateTimer();
        _closeTimer.IsRepeating = false;
        _closeTimer.Tick += AutoClose;
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _timer.Tick -= Poll;
            StopAutoClose();
            _closeTimer.Tick -= AutoClose;
            _opening.Clear();
            _launching.Clear();
            _openUsbMenu = null;
        };
        _timer.Start();
        _ = RefreshUsbAsync();
    }

    private void StopAutoClose()
    {
        _closeDeadline = 0;
        _closeTimer.Stop();
    }

    private void ArmAutoClose()
    {
        if (_closed || !AppWindow.IsVisible || _opening.Count != 0 || _launching.Count != 0 || _openUsbMenu is not null) return;
        _closeDeadline = Environment.TickCount64 + AutoCloseMilliseconds;
        _closeTimer.Interval = TimeSpan.FromMilliseconds(AutoCloseMilliseconds);
        _closeTimer.Start();
    }

    private void AutoClose(DispatcherQueueTimer timer, object args)
    {
        if (_closed || _closeDeadline == 0) return;
        // A tick queued before the last reset must not shorten the new grace period.
        long remaining = _closeDeadline - Environment.TickCount64;
        if (remaining > 0)
        {
            timer.Interval = TimeSpan.FromMilliseconds(remaining);
            timer.Start();
            return;
        }
        if (AppWindow.IsVisible) CloseNow();
        else StopAutoClose();
    }

    private void CloseNow()
    {
        if (_closed) return;
        StopAutoClose();
        _closeWindow(this);
    }

    private void SizeWindow()
    {
        var window = AppWindow;
        var area = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest);
        var scale = Math.Max(96u, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this))) / 96d;
        int width = (int)Math.Ceiling(704 * scale), height = (int)Math.Ceiling(560 * scale);
        if (area is null) { window.Resize(new SizeInt32(width, height)); return; }
        var work = area.WorkArea;
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);
        window.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height), area);
    }

    private static nint HandleWindowCommand(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        const uint WmSysCommand = 0x0112, WmNcDestroy = 0x0082;
        const uint ScMove = 0xF010, ScMinimize = 0xF020;
        // No caption to drag; also ignore Move/Minimize sent by the system menu or keyboard.
        if (message == WmSysCommand && (wParam & 0xFFF0) is ScMove or ScMinimize) return 0;
        if (message == WmNcDestroy) RemoveWindowSubclass(window, WindowCommands, id);
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private async void Poll(DispatcherQueueTimer sender, object args)
    {
        if (_closed) return;
        RefreshFiles();
        RefreshPrograms();
        await RefreshUsbAsync();
    }

    private void RefreshFiles()
    {
        UpdateFiles(_latest, LessonFiles.Latest(_accountId));
        UpdateFiles(_recent, LessonFiles.Recent(_accountId));
    }

    private FrameworkElement FileSection(string title, string empty, Grid row)
    {
        for (int i = 0; i < FileCount; i++)
        {
            var icon = new Image { Width = 36, Height = 36 };
            var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
            var progress = new ProgressBar { Visibility = Visibility.Collapsed };
            var tile = new Button
            {
                Content = new StackPanel { Spacing = 5, Children = { icon, name, progress } },
                Padding = new Thickness(6, 7, 6, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed,
            };
            tile.Click += OpenFile;
            Grid.SetColumnSpan(tile, 2);
            Place(row, tile, i * 2);
        }
        var emptyLabel = new TextBlock { Text = empty, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumnSpan(emptyLabel, FileCount * 2);
        row.Children.Add(emptyLabel);
        row.MinHeight = 74;
        return Section(title, row);
    }

    private void UpdateFiles(Grid row, IReadOnlyList<LessonFile> files)
    {
        row.Children[FileCount].Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < FileCount; i++)
        {
            var tile = (Button)row.Children[i];
            if (i >= files.Count)
            {
                UpdateFileFeedback(tile, null);
                tile.Tag = null;
                tile.Visibility = Visibility.Collapsed;
                continue;
            }
            var file = files[i];
            tile.Tag = file;
            // Half-tile columns center short rows without expanding individual tiles.
            int column = FileCount - files.Count + i * 2;
            if (Grid.GetColumn(tile) != column) Grid.SetColumn(tile, column);
            tile.Visibility = Visibility.Visible;
            var content = (StackPanel)tile.Content;
            var label = (TextBlock)content.Children[1];
            if (label.Text != file.Entry.Name)
            {
                label.Text = file.Entry.Name;
                ((Image)content.Children[0]).Source = ShellFileIcons.GetImage(label.Text, folder: false, large: true);
                AutomationProperties.SetName(tile, label.Text);
                ToolTipService.SetToolTip(tile, label.Text);
            }
            UpdateFileFeedback(tile, file);
        }
    }

    private static (CloudFolder Folder, long Id) FileKey(LessonFile file) => (file.Folder, file.Entry.Id);

    private void UpdateFileFeedback(Button tile, LessonFile? file)
    {
        var operation = file is null ? null : _opening.GetValueOrDefault(FileKey(file));
        tile.IsEnabled = operation is null;
        var bar = (ProgressBar)((StackPanel)tile.Content).Children[2];
        // Latest and Recent can contain different revisions of the same file.
        if (operation is { Downloading: true } && operation.File.Entry == file?.Entry)
        {
            bar.IsIndeterminate = !operation.Percent.HasValue;
            bar.Value = operation.Percent.GetValueOrDefault();
            bar.Visibility = Visibility.Visible;
        }
        else
        {
            bar.Visibility = Visibility.Collapsed;
            bar.IsIndeterminate = false;
        }
    }

    private void RefreshFileFeedback((CloudFolder Folder, long Id) key)
    {
        UpdateRow(_latest);
        UpdateRow(_recent);

        void UpdateRow(Grid row)
        {
            for (int i = 0; i < FileCount; i++)
            {
                var tile = (Button)row.Children[i];
                if (tile.Tag is LessonFile file && FileKey(file) == key) UpdateFileFeedback(tile, file);
            }
        }
    }

    private async void OpenFile(object sender, RoutedEventArgs args)
    {
        if (_closed || sender is not Button { Tag: LessonFile file }) return;
        var key = FileKey(file);
        if (_opening.ContainsKey(key)) return;
        var progress = new FileOpen(file, DispatcherQueue, UpdateDownload);
        _opening.Add(key, progress);
        StopAutoClose();
        RefreshFileFeedback(key);
        try
        {
            await _open(file, progress);
            if (!_closed) RefreshFiles();
        }
        catch (Exception ex) { ShowError("无法打开课件", ex); }
        finally
        {
            if (!_closed)
            {
                _opening.Remove(key);
                RefreshFileFeedback(key);
                ArmAutoClose();
            }
        }
    }

    private void UpdateDownload(FileOpen operation)
    {
        var key = FileKey(operation.File);
        if (!_closed && _opening.GetValueOrDefault(key) == operation) RefreshFileFeedback(key);
    }

    private sealed class FileOpen(LessonFile file, DispatcherQueue dispatcher, Action<FileOpen> update)
        : IProgress<(long Received, long? Total)>
    {
        internal LessonFile File { get; } = file;
        internal bool Downloading { get; private set; }
        internal double? Percent { get; private set; }

        public void Report((long Received, long? Total) value)
        {
            dispatcher.TryEnqueue(() =>
            {
                Downloading = true;
                Percent = value.Total is long total && total > 0 ? Math.Clamp(100d * value.Received / total, 0, 100) : null;
                update(this);
            });
        }
    }

    private void RefreshPrograms()
    {
        var options = DesktopPreferences.Shared.Current;
        if (ReferenceEquals(options.QuickPrograms, _programOptions?.QuickPrograms) &&
            ReferenceEquals(options.QuickProgramAppearance, _programOptions?.QuickProgramAppearance)) return;
        _programOptions = options;
        _programs.Children.Clear();
        _programs.RowDefinitions.Clear();
        _programs.RowSpacing = 6;

        int slots = options.QuickProgramSlotCount;
        for (int i = 0; i < slots; i++)
        {
            string? value = i < options.QuickPrograms.Length ? options.QuickPrograms[i] : null;
            var appearance = i < options.QuickProgramAppearance.Length ? options.QuickProgramAppearance[i] : null;
            bool configured = QuickLaunchTarget.TryParse(value, out var target);
            string? path = target.Executable;
            bool hasExe = path is not null && File.Exists(path);
            bool available = hasExe || target.Link is not null;
            string name = $"未设置（{i + 1}）";
            if (configured)
            {
                name = !string.IsNullOrWhiteSpace(appearance?.DisplayName) ? appearance.DisplayName.Trim()
                    : target.Link is { } link ? link.Host : ProgramName(path!, hasExe);
            }

            ImageSource? icon = configured && QuickLaunchTarget.GetIconPath(appearance?.IconPath) is { } iconPath
                ? ProgramIcon(iconPath, custom: true) : null;
            icon ??= hasExe ? ProgramIcon(path!, custom: false) : null;
            icon ??= ShellFileIcons.GetImage(target.Link is null ? "program.exe" : "link.url", folder: false);
            var text = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button
            {
                IsEnabled = available,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = Inline(new Image { Source = icon, Width = 20, Height = 20 }, text),
            };
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, available ? value : configured ? $"程序不存在：{path}"
                : string.IsNullOrWhiteSpace(value) ? "在设置中配置快速启动" : "快速启动目标无效，请检查设置");
            if (available)
            {
                var key = LaunchKey(target.Link?.AbsoluteUri ?? path!, target.Arguments, isLink: target.Link is not null);
                button.Tag = key;
                button.Click += (_, _) => LaunchProgram(target, key);
                UpdateProgramFeedback(button);
            }

            int index = i % ProgramColumns;
            if (index == 0) _programs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int count = Math.Min(ProgramColumns, slots - (i - index));
            Grid.SetRow(button, i / ProgramColumns);
            Grid.SetColumnSpan(button, 2);
            Place(_programs, button, ProgramColumns - count + index * 2);
        }
    }

    private static string ProgramName(string path, bool available)
    {
        if (available)
        {
            try
            {
                string? description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(description)) return description;
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException) { }
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    private void LaunchProgram(QuickLaunchTarget target, (string Target, string Arguments) key)
    {
        if (target.Link is { } link)
        {
            Launch(key, new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
            return;
        }
        if (target.Executable is not { } path) return;
        Launch(key, new ProcessStartInfo(path)
        {
            Arguments = target.Arguments,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
        });
    }

    private static (string Target, string Arguments) LaunchKey(string target, string arguments = "", bool isLink = false) =>
        (isLink ? target : target.ToUpperInvariant(), arguments);

    private void UpdateProgramFeedback(Button button)
    {
        if (button.Tag is not ValueTuple<string, string> key) return;
        bool launching = _launching.Contains(key);
        button.IsEnabled = !launching;
        var text = (TextBlock)((Grid)button.Content).Children[1];
        text.Text = launching ? LaunchingLabel : AutomationProperties.GetName(button);
        AutomationProperties.SetItemStatus(button, launching ? LaunchingLabel : "");
    }

    private void RefreshLaunchFeedback()
    {
        foreach (Button button in _programs.Children) UpdateProgramFeedback(button);
        UpdateUsbFeedback();
    }

    private static ImageSource? ProgramIcon(string path, bool custom)
    {
        try
        {
            bool ico = custom && Path.GetExtension(path.AsSpan()).Equals(".ico", StringComparison.OrdinalIgnoreCase);
            using var icon = !custom ? System.Drawing.Icon.ExtractIcon(path, 0, smallIcon: false)
                : ico ? new System.Drawing.Icon(path, 32, 32) : null;
            using var bitmap = custom && !ico ? new System.Drawing.Bitmap(path) : icon?.ToBitmap();
            if (bitmap is null) return null;
            using var stream = new MemoryStream();
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            stream.Position = 0;
            using var source = stream.AsRandomAccessStream();
            var image = new BitmapImage();
            image.SetSource(source);
            return image;
        }
        // GDI+ can report a malformed image as OutOfMemoryException.
        catch (Exception ex) when (ex is ExternalException or IOException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task RefreshUsbAsync()
    {
        if (_closed || _checkingDrives) return;
        _checkingDrives = true;
        try
        {
            var drives = await Task.Run(FindUsbDrives);
            if (_closed || _drives.AsSpan().SequenceEqual(drives)) return;
            _drives = drives;
            _usb.Flyout?.Hide();
            _usb.Flyout = null;
            if (drives.Length >= 2)
            {
                var menu = new MenuFlyout();
                foreach (var drive in drives)
                {
                    var item = new MenuFlyoutItem { Text = drive.Label, Tag = drive };
                    item.Click += (_, _) => LaunchDrive(drive);
                    menu.Items.Add(item);
                }
                menu.Opening += (_, _) =>
                {
                    if (_closed) return;
                    _openUsbMenu = menu;
                    StopAutoClose();
                };
                menu.Closed += (_, _) =>
                {
                    if (_openUsbMenu != menu) return;
                    _openUsbMenu = null;
                    ArmAutoClose();
                };
                _usb.Flyout = menu;
            }
            UpdateUsbFeedback();
        }
        finally { _checkingDrives = false; }
    }

    private readonly record struct UsbDrive(string Root, string Label);

    private void LaunchDrive(UsbDrive drive) =>
        Launch(LaunchKey(drive.Root), new ProcessStartInfo(drive.Root) { UseShellExecute = true });

    private void UpdateUsbFeedback()
    {
        string label = _drives.Length switch
        {
            0 => "打开U盘（未插入）",
            1 => $"打开U盘（{_drives[0].Root[..2]}）",
            _ => $"打开U盘（{_drives.Length} 个）",
        };
        bool launching = false;
        if (_usb.Flyout is MenuFlyout menu)
        {
            foreach (MenuFlyoutItem item in menu.Items)
            {
                if (item.Tag is not UsbDrive drive) continue;
                bool busy = _launching.Contains(LaunchKey(drive.Root));
                item.IsEnabled = !busy;
                item.Text = busy ? $"{drive.Label} · {LaunchingLabel}" : drive.Label;
                launching |= busy;
            }
        }
        else if (_drives.Length == 1) launching = _launching.Contains(LaunchKey(_drives[0].Root));
        _usb.IsEnabled = _drives.Length > 1 || (_drives.Length == 1 && !launching);
        _usbImage.Opacity = _drives.Length != 0 ? 1 : 0.4;
        _usbText.Text = launching ? $"{label} · {LaunchingLabel}" : label;
        AutomationProperties.SetName(_usb, _usbText.Text);
        ToolTipService.SetToolTip(_usb, _drives.Length == 1 ? _drives[0].Label : label);
    }

    private static UsbDrive[] FindUsbDrives()
    {
        List<UsbDrive>? drives = null;
        var descriptor = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    // Removable flash drives and USB disks reported as fixed both belong here.
                    var type = drive.DriveType;
                    if (type is not (DriveType.Removable or DriveType.Fixed) ||
                        (type == DriveType.Fixed && !IsUsbDisk(drive.Name, descriptor)) || !drive.IsReady)
                        continue;
                    string root = drive.Name;
                    string label = drive.VolumeLabel;
                    (drives ??= []).Add(new(root, string.IsNullOrWhiteSpace(label) ? root : $"{label} ({root[..2]})"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The volume may have just been removed. */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { ArrayPool<byte>.Shared.Return(descriptor); }
        return drives?.ToArray() ?? [];
    }

    private static bool IsUsbDisk(string root, byte[] descriptor)
    {
        using var volume = CreateFileW($@"\\.\{root[0]}:", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        // IOCTL_STORAGE_QUERY_PROPERTY; query zero = StorageDeviceProperty / PropertyStandardQuery.
        StoragePropertyQuery query = default;
        return !volume.IsInvalid && DeviceIoControl(volume, 0x002d1400, ref query, 12, descriptor, descriptor.Length,
            out int returned, IntPtr.Zero) && returned >= 32 && BitConverter.ToInt32(descriptor, 28) == 7; // BusTypeUsb
    }

    private void HideSubject()
    {
        try
        {
            DesktopPreferences.Shared.Update(current => current.HiddenSubjects.Contains(_subject, StringComparer.OrdinalIgnoreCase)
                ? current
                : current with { HiddenSubjects = [.. current.HiddenSubjects, _subject] });
            CloseNow();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowError("无法保存设置", ex); }
    }

    private async void Launch((string Target, string Arguments) key, ProcessStartInfo startInfo)
    {
        if (_closed || !_launching.Add(key)) return;
        StopAutoClose();
        RefreshLaunchFeedback();
        try
        {
            // Give the launching label a chance to paint even if the shell returns immediately.
            await Task.WhenAll(Task.Delay(150), Task.Run(() =>
            {
                using var process = Process.Start(startInfo);
            }));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            ShowError("无法打开", ex);
        }
        finally
        {
            if (!_closed)
            {
                _launching.Remove(key);
                RefreshLaunchFeedback();
                ArmAutoClose();
            }
        }
    }

    private void ShowError(string title, Exception error)
    {
        if (_closed) return;
        _error.Title = title;
        _error.Message = error.Message;
        _error.IsOpen = true;
        _error.StartBringIntoView();
    }

    private static Button Command(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Heading(string title, double size, AutomationHeadingLevel level)
    {
        var heading = new TextBlock
        {
            Text = title,
            FontSize = size,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetHeadingLevel(heading, level);
        return heading;
    }

    private static Border Section(string title, Grid row)
    {
        var border = (Border)XamlReader.Load($$"""
            <Border xmlns='{{XamlNamespace}}' Background='{ThemeResource LayerFillColorDefaultBrush}'
                    BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='8' Padding='12,8' />
            """);
        border.Child = new StackPanel { Spacing = 6, Children = { Heading(title, 14, AutomationHeadingLevel.Level2), row } };
        return border;
    }

    private static Grid Columns(int count)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        for (int i = 0; i < count; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    private static void Place(Grid grid, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static Grid Inline(Image image, TextBlock text)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        text.VerticalAlignment = VerticalAlignment.Center;
        Place(grid, image, 0);
        Place(grid, text, 1);
        return grid;
    }

    private static Image AssetIcon(string name) => new()
    {
        Source = new SvgImageSource(new Uri($"ms-appx:///Assets/{name}")),
        Width = 20,
        Height = 20,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId, QueryType, AdditionalParameters;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input,
        int inputSize, [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr window);

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc handler, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc handler, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
