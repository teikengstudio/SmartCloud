// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartCloud.Client;
using SmartCloud.Protocol;
using Windows.System;

namespace SmartCloud.Desktop
{
    internal sealed record SmartCloudCrumb(string Label, CloudFolder? Folder);

    internal sealed record SmartCloudRow(string Label, string Glyph, Guid? AccountId, CloudFolder? Folder, CloudEntry? Entry = null, string Subtitle = "", CloudStorageUsage? Space = null, bool CurrentSubject = false)
    {
        public bool IsFile => Entry is { IsFolder: false };
        public bool IsFolder => Entry is { IsFolder: true };
        public string Size => Entry?.Size is { } size ? DesktopText.FormatSize(size) : string.Empty;
        private bool HasUsageRatio => Space is { TotalBytes: > 0, UsedBytes: not null };
        public double UsagePercent => Space is { TotalBytes: > 0 and long total, UsedBytes: long used } ? Math.Min(100, 100d * used / total) : 0;
        public Visibility UsageVisibility => HasUsageRatio && !CurrentSubject ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActiveUsageVisibility => HasUsageRatio && CurrentSubject ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CurrentSubjectVisibility => CurrentSubject ? Visibility.Visible : Visibility.Collapsed;
        public string Detail => Space switch
        {
            { TotalBytes: long total, UsedBytes: long used } => $"已用 {DesktopText.FormatQuota(used)} / 共 {DesktopText.FormatQuota(total)}",
            { TotalBytes: long total } => $"已用空间未知 / 共 {DesktopText.FormatQuota(total)}",
            { UsedBytes: long used } => $"已用 {DesktopText.FormatQuota(used)} / 总空间未知",
            _ => Subtitle,
        };
        public Windows.UI.Text.FontWeight DriveWeight => CurrentSubject ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
    }

    public sealed partial class SmartCloudBrowser : UserControl
    {
        private const string DriveGlyph = "\uEDA2";
        private const string AccountGlyph = "\uE77B";
        private const string FolderGlyph = "\uE8B7";
        private const string FileGlyph = "\uE8A5";
        private const string ThisPcGlyph = "\uE7F4";
        private const string LessonDriveGlyph = "\uE7BE";
        private readonly SmartCloudWorkspace _workspace = SmartCloudWorkspace.Shared;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Stack<SmartCloudCrumb[]> _back = new();
        private readonly Stack<SmartCloudCrumb[]> _forward = new();
        private SmartCloudConnection? _startConnection;
        private SmartCloudCrumb[]? _startTrail;
        private string _filter = string.Empty;
        private bool _addressOpening;
        internal event Action<string>? LocationChanged;
        private SmartCloudCrumb[] _trail = HomeTrail();
        private SmartCloudConnection? _connection;
        private CancellationTokenSource? _navigation;
        private IReadOnlyList<CloudEntry>? _shownSnapshot;
        private Action? _retry;
        private ContentDialog? _dialog;
        private bool _started;
        private bool _closed;
        private bool _transferInProgress;

        public SmartCloudBrowser() : this(null, null) { }

        internal SmartCloudBrowser(SmartCloudConnection? startConnection, SmartCloudCrumb[]? startTrail, DesktopLaunch? launch = null)
        {
            _startConnection = startConnection;
            _startTrail = startTrail;
            _launch = launch;
            InitializeComponent();
            Address.ItemsSource = _trail;
            InitializeTaskStatus();
            InitializeNotifications();
            InitializeRibbon();
        }

        private static string L(string key) => DesktopText.Get(key);
        private static SmartCloudCrumb[] HomeTrail() => [new(L("ThisPC"), null)];
        private CloudFolder? CurrentFolder => _trail[^1].Folder;

        internal bool IsInDrive(SmartCloudConnection connection, Guid accountId, long diskId) =>
            !_closed && _connection == connection && CurrentFolder is { } folder && folder.AccountId == accountId && folder.DiskId == diskId;

        private async void Browser_Loaded(object sender, RoutedEventArgs e)
        {
            if (_started || _closed)
                return;
            _started = true;
            _workspace.ConnectionChanged += Workspace_Changed;
            DesktopApp.Instance.SubjectChanged += LessonChanged;
            Workspace_Changed();
            _browserReady.TrySetResult();
            if (_launch is { } request)
            {
                await HandleLaunchAsync(request);
                return;
            }
            if (_startTrail is { } trail)
            {
                var startConnection = _startConnection;
                _startConnection = null;
                _startTrail = null;
                if (startConnection is not null && startConnection == _connection && trail[^1].Folder is { } target &&
                    startConnection.Catalog.Accounts.Any(account => account.Id == target.AccountId))
                    Show(trail);
                return;
            }
            await OpenInitialLessonAsync();
        }

        internal void CloseBrowser()
        {
            if (_closed)
                return;
            _closed = true;
            DesktopApp.Instance.SubjectChanged -= LessonChanged;
            _browserReady.TrySetResult();
            _stagedUpdate?.Dispose();
            DetachNotifications();
            _dialog?.Hide();
            _workspace.ConnectionChanged -= Workspace_Changed;
            _workspace.ToolbarChanged -= UpdateQuickToolbar;
            DetachTaskStatus();
            DetachConnection();
            CancelNavigation();
            _lifetime.Cancel();
            _lifetime.Dispose();
        }

        private void DetachConnection()
        {
            if (_connection is { } previous)
            {
                previous.DataChanged -= Connection_DataChanged;
                previous.DiagnosticsChanged -= Connection_DiagnosticsChanged;
                previous.AutomaticRefreshCompleted -= AutomaticRefreshCompleted;
            }
        }

        private void Workspace_Changed()
        {
            if (_cut?.Connection == _connection && _connection != _workspace.Connection)
                _cut = null;
            DetachConnection();
            _connection = _workspace.Connection;
            if (_connection is { } connection)
            {
                connection.DataChanged += Connection_DataChanged;
                connection.DiagnosticsChanged += Connection_DiagnosticsChanged;
                connection.AutomaticRefreshCompleted += AutomaticRefreshCompleted;
            }
            _back.Clear();
            _forward.Clear();
            Show(HomeTrail());
            UpdateDiagnostics();
        }

        private void Connection_DataChanged() => DispatcherQueue.TryEnqueue(ApplyConnectionData);

        private void ApplyConnectionData()
        {
            if (_closed)
                return;
            RenderDrives();
            if (CurrentFolder is { } folder)
            {
                if (_connection?.Catalog.Accounts.Any(account => account.Id == folder.AccountId) == false)
                {
                    _back.Clear();
                    _forward.Clear();
                    Show(HomeTrail());
                }
                else
                    RenderFolder();
            }
            UpdatePastFilesVisibility();
            CheckMissingLessonAccount();
        }

        private void Connection_DiagnosticsChanged() => DispatcherQueue.TryEnqueue(UpdateDiagnostics);
        private void UpdateDiagnostics()
        {
            if (!_closed && DeveloperButton.IsChecked == true)
                Diagnostics.Text = _connection?.Diagnostics ?? string.Empty;
        }

        private void RenderDrives()
        {
            var accounts = new List<SmartCloudRow>();
            var shared = new List<SmartCloudRow>();
            if (_connection is { } connection)
            {
                var activeAccount = DesktopApp.Instance.FindCurrentAccount(connection)?.Id;
                var seenDiskIds = new HashSet<long>();
                foreach (var account in connection.Catalog.Accounts.OrderBy(account => AccountTitle(account), StringComparer.CurrentCultureIgnoreCase))
                {
                    var drives = connection.Drives(account.Id);
                    var personal = drives.FirstOrDefault(drive => drive.IsPersonal);
                    bool active = account.Id == activeAccount;
                    accounts.Add(new(AccountTitle(account), active ? LessonDriveGlyph : personal is null ? AccountGlyph : DriveGlyph, account.Id,
                        personal is null ? null : Root(personal), Subtitle: L(personal is null ? "SmartCloudAccount" : "SmartCloudPersonalDrive"),
                        Space: personal is null ? null : connection.StorageUsage(account.Id, personal.DiskId), CurrentSubject: active));
                    foreach (var drive in drives)
                        if (!drive.IsPersonal && seenDiskIds.Add(drive.DiskId))
                            shared.Add(new(drive.Name, DriveGlyph, null, Root(drive)));
                }
                RememberSharedAliases(connection, seenDiskIds);
            }
            RenderShortcuts(accounts, shared);
            if (CurrentFolder is not null)
                return;
            if (_filter.Length > 0)
            {
                accounts.RemoveAll(row => !MatchesFilter(row.Label) && !MatchesFilter(row.Subtitle));
                shared.RemoveAll(row => !MatchesFilter(row.Label));
            }
            UpdateHomeList(AccountsList, accounts);
            UpdateHomeList(SharedList, shared);
            AccountsHeading.Text = $"{L("SmartCloudDrives")} ({accounts.Count})";
            SharedHeading.Text = $"{L("SmartCloudNetworkLocations")} ({shared.Count})";
            SharedHeader.Visibility = SharedList.Visibility = shared.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            HomeEmpty.Visibility = accounts.Count == 0 && shared.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HomeEmpty.Text = _filter.Length == 0 ? L("SmartCloudNoTeacherDrives") : L("SmartCloudNoMatches");
            UpdateStatus();
        }

        private bool MatchesFilter(string name) => name.Contains(_filter, StringComparison.CurrentCultureIgnoreCase);

        private static void UpdateHomeList(ListViewBase list, List<SmartCloudRow> rows)
        {
            if (list.ItemsSource is IEnumerable<SmartCloudRow> old && old.SequenceEqual(rows))
                return;
            var selected = list.SelectedItem as SmartCloudRow;
            list.ItemsSource = rows;
            if (selected is not null)
                list.SelectedItem = rows.FirstOrDefault(row => selected.AccountId is { } id ? row.AccountId == id : row.Folder == selected.Folder);
        }

        private void HomeSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_started)
                return;
            if (e.AddedItems.Count > 0)
                (ReferenceEquals(sender, AccountsList) ? SharedList : AccountsList).SelectedItem = null;
            UpdateRibbonSelection();
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (!_started)
                return;
            bool home = CurrentFolder is null;
            int count = home ? AccountsList.Items.Count + SharedList.Items.Count : FilesList.Items.Count;
            int selected = home ? (AccountsList.SelectedItem is not null || SharedList.SelectedItem is not null ? 1 : 0) : FilesList.SelectedItems.Count;
            Status.Text = _connection is null ? L(_workspace.SettingsReadFailed ? "SmartCloudSettingsFailed" : "SmartCloudNotConfigured")
                : !home && _shownSnapshot is null ? string.Empty
                : count == 0 && _filter.Length != 0 ? L("SmartCloudNoMatches")
                : string.Format(L("SmartCloudItemCount"), count);
            SelectionStatus.Text = selected == 0 ? string.Empty
                : !home && selected == 1 && FilesList.SelectedItem is SmartCloudRow { Entry.Size: long size }
                    ? $"{L("SmartCloudOneSelected")}  |  {DesktopText.FormatSize(size)}"
                    : string.Format(L("SmartCloudSelectedCount"), selected);
        }

        private static CloudFolder Root(CloudDrive drive) => new(drive.AccountId, drive.DiskId, 0);
        private static string AccountTitle(CloudAccount account)
        {
            var name = string.IsNullOrWhiteSpace(account.Nickname) ? account.LoginName : account.Nickname;
            return string.IsNullOrWhiteSpace(account.Subject) ? name : $"{name}（{account.Subject}）";
        }

        private void RenderFolder(bool force = false)
        {
            if (CurrentFolder is not { } folder || _connection is not { } connection)
                return;
            var snapshot = connection.Content.Cached(folder);
            if (!force && ReferenceEquals(snapshot, _shownSnapshot) && FilesList.ItemsSource is not null)
                return;
            _shownSnapshot = snapshot;
            var selected = FilesList.SelectedItems.OfType<SmartCloudRow>().Select(row => row.Entry).ToHashSet();
            var rows = snapshot is null ? [] : OrderFolderEntries(snapshot.Where(entry => VisibleEntry(folder, entry) && (_filter.Length == 0 || MatchesFilter(entry.Name))))
                .Select(entry => new SmartCloudRow(entry.Name, entry.IsFolder ? FolderGlyph : FileGlyph, null, null, entry)).ToArray();
            ApplyFolderLayout(rows, selected);
            UpdateRibbonSelection();
            UpdateStatus();
        }

        private void CancelNavigation()
        {
            _navigation?.Cancel();
            _navigation?.Dispose();
            _navigation = null;
        }

        private void Show(SmartCloudCrumb[] trail, bool refresh = true)
        {
            CancelNavigation();
            _navigation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _trail = trail;
            EndAddressEdit();
            _filter = string.Empty;
            LocationFilter.Text = string.Empty;
            _shownSnapshot = null;
            FilesList.ItemsSource = null;
            _automaticBaseline = CurrentFolder is { } folder ? _connection?.Content.Cached(folder) : null;
            DismissNotice("visible-files-changed");
            Address.ItemsSource = trail;
            AddressIcon.Glyph = trail.Length switch { 1 => ThisPcGlyph, 2 => DriveGlyph, _ => FolderGlyph };
            LocationChanged?.Invoke(trail[^1].Label);
            BackButton.IsEnabled = _back.Count > 0;
            ForwardButton.IsEnabled = _forward.Count > 0;
            UpButton.IsEnabled = trail.Length > 1;
            HomeContent.Visibility = trail.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
            FolderContent.Visibility = trail.Length == 1 ? Visibility.Collapsed : Visibility.Visible;
            StatusLayoutButtons.Visibility = FolderContent.Visibility;
            UpdateRibbonSelection();
            EnrollButton.IsEnabled = RefreshButton.IsEnabled = _connection is not null;
            Notice.IsOpen = false;
            Progress.Visibility = Visibility.Collapsed;
            _retry = null;
            RenderDrives();
            UpdatePastFilesVisibility();
            if (trail.Length > 1)
            {
                RenderFolder();
                if (CurrentFolder is { } initialFolder && _connection is { } connection && _navigation is { } navigation)
                {
                    var token = navigation.Token;
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        if (!_closed && !token.IsCancellationRequested && CurrentFolder == initialFolder)
                            await DesktopApp.Instance.MaybeShowQuickLessonAsync(connection, initialFolder, token);
                    });
                }
                if (refresh) QueueRefresh();
            }
            else CheckMissingLessonAccount();
        }

        private void Navigate(SmartCloudCrumb[] trail, bool refresh = true)
        {
            if (_trail.SequenceEqual(trail))
                return;
            _back.Push(_trail);
            _forward.Clear();
            Show(trail, refresh);
        }

        private void Back()
        {
            if (_back.TryPop(out var trail))
            {
                _forward.Push(_trail);
                Show(trail);
            }
        }

        private void Forward()
        {
            if (_forward.TryPop(out var trail))
            {
                _back.Push(_trail);
                Show(trail);
            }
        }

        private void Up()
        {
            if (_trail.Length > 1)
                Navigate(_trail[..^1]);
        }

        private void Address_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs e)
        {
            if (e.Index >= 0 && e.Index < _trail.Length - 1)
                Navigate(_trail[..(e.Index + 1)]);
        }

        private void BeginAddressEdit()
        {
            if (_closed || _dialog is not null || _addressOpening)
                return;
            ShowRibbonPage(null, null);
            if (AddressEdit.Visibility != Visibility.Visible)
            {
                AddressEdit.Text = CurrentFolder is null ? L("ThisPC") : CanonicalPath(null) ?? string.Empty;
                Address.Visibility = Visibility.Collapsed;
                AddressEdit.Visibility = Visibility.Visible;
            }
            AddressEdit.Focus(FocusState.Keyboard);
            AddressEdit.SelectAll();
        }

        private void EndAddressEdit()
        {
            if (AddressEdit.Visibility != Visibility.Visible)
                return;
            Address.Visibility = Visibility.Visible;
            if (AddressEdit.FocusState != FocusState.Unfocused && !Address.Focus(FocusState.Keyboard))
                LocationFilter.Focus(FocusState.Keyboard);
            AddressEdit.Visibility = Visibility.Collapsed;
        }

        private void AddressStrip_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (AddressEdit.Visibility == Visibility.Collapsed)
                BeginAddressEdit();
        }

        private void AddressEdit_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (_dialog is not null)
                return;
            e.Handled = true;
            BeginAddressEdit();
        }

        private async void AddressEdit_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key is not (VirtualKey.Escape or VirtualKey.Enter))
                return;
            e.Handled = true;
            if (_addressOpening)
                return;
            if (e.Key == VirtualKey.Escape)
            {
                EndAddressEdit();
                return;
            }
            _addressOpening = AddressEdit.IsReadOnly = true;
            try
            {
                if (await OpenRequestedPathAsync(new(Path: AddressEdit.Text), fromAddress: true) && !_closed)
                    EndAddressEdit();
            }
            finally
            {
                _addressOpening = AddressEdit.IsReadOnly = false;
            }
        }

        private void QueueRefresh()
        {
            var navigation = _navigation;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!_closed && navigation == _navigation)
                    _ = RefreshAsync();
            });
        }

        private async Task RefreshAsync()
        {
            if (_connection is not { } connection || _navigation is not { } navigation)
                return;
            var folder = CurrentFolder;
            var token = navigation.Token;
            var success = await RunAsync(connection, "Refresh", async ct =>
            {
                if (folder is { } address)
                    await connection.Content.RefreshAsync(address, ct).ConfigureAwait(false);
                else if (!await connection.RefreshDrivesAsync(ct).ConfigureAwait(false))
                    throw new InvalidOperationException();
            }, token, QueueRefresh, "SmartCloudRefreshFailed");
            if (!success || token.IsCancellationRequested || folder is not { } refreshed)
                return;
            _automaticBaseline ??= connection.Content.Cached(refreshed);
            _ = PrefetchAsync(connection, refreshed, token);
        }

        private static async Task PrefetchAsync(SmartCloudConnection connection, CloudFolder folder, CancellationToken ct)
        {
            try
            {
                await connection.RunAsync(token => connection.Content.PrefetchChildrenAsync(folder, token), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                connection.Record("Prefetch", ex);
            }
        }

        private Task<bool> RunAsync(SmartCloudConnection connection, string operation, Func<CancellationToken, Task> work,
            CancellationToken token, Action? retry = null, string error = "SmartCloudOperationFailed") =>
            RunTaskAsync(connection, operation, (_, ct) => work(ct), token, retry, error);

        private async Task<bool> RunTaskAsync(SmartCloudConnection connection, string operation, Func<DesktopTask?, CancellationToken, Task> work,
            CancellationToken token, Action? retry = null, string error = "SmartCloudOperationFailed", string? subject = null)
        {
            if (_closed || token.IsCancellationRequested || connection != _connection)
                return false;
            var navigation = _navigation;
            var task = AddTask(operation, subject);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            task?.TrackCancellation(cancellation);
            if (task is null) Progress.Visibility = Visibility.Visible;
            Notice.IsOpen = false;
            try
            {
                await connection.RunAsync(ct =>
                {
                    if (task is not null)
                        DispatcherQueue.TryEnqueue(() => task.Update("进行中"));
                    return work(task, ct);
                }, cancellation.Token);
                task?.Finish(DesktopTaskOutcome.Succeeded);
                return !_closed && !token.IsCancellationRequested && connection == _connection;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested || connection != _connection)
            {
                task?.Finish(DesktopTaskOutcome.Cancelled);
                return false;
            }
            catch (Exception ex)
            {
                task?.Finish(DesktopTaskOutcome.Failed);
                connection.Record(operation, ex);
                if (!_closed && connection == _connection && navigation == _navigation)
                {
                    if (task is null) ShowNotice(error, retry);
                    else NotifyTaskFailure(task, ex, error, retry, safeRetry: operation is "Read account drives" or "打开指定路径", retryWork: () =>
                        RunTaskAsync(connection, operation, work, token, retry, error, subject));
                }
                return false;
            }
            finally
            {
                connection.NotifyDataChanged();
                if (task is null && !_closed && navigation == _navigation)
                    Progress.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowNotice(string key, Action? retry = null)
        {
            _retry = retry;
            Notice.Message = L(key);
            RetryButton.Visibility = retry is null ? Visibility.Collapsed : Visibility.Visible;
            Notice.IsOpen = true;
        }

        private async Task<SmartCloudCrumb[]?> ResolveRowTrailAsync(SmartCloudRow row, bool initial = false)
        {
            if (_closed || _connection is not { } connection || _navigation is not { } navigation)
                return null;
            if (row.Folder is { } address && connection.Catalog.Accounts.Any(a => a.Id == address.AccountId))
                return [.. HomeTrail(), new(row.Label, address)];
            if (row.AccountId is { } id && connection.Catalog.Accounts.FirstOrDefault(a => a.Id == id) is { } account)
            {
                var drives = connection.Drives(id);
                if (drives.Length == 0)
                {
                    async Task ReadDrives(CancellationToken ct) => drives = await connection.ReadDrivesAsync(id, ct).ConfigureAwait(false);
                    if (initial)
                        await connection.RunAsync(ReadDrives, navigation.Token);
                    else if (!await RunAsync(connection, "Read account drives", ReadDrives, navigation.Token))
                        return null;
                }
                if (_closed || navigation != _navigation || connection != _connection || !connection.Catalog.Accounts.Any(a => a.Id == id))
                    return null;
                if (drives.FirstOrDefault(drive => drive.IsPersonal) is { } personal)
                    return [.. HomeTrail(), new(AccountTitle(account), Root(personal))];
                if (!initial)
                    ShowNotice("SmartCloudNoPersonalDrive");
            }
            if (row.Entry is { IsFolder: true } entry && CurrentFolder is { } parent && connection.Content.Cached(parent)?.Contains(entry) == true)
                return [.. _trail, new(entry.Name, parent with { FolderId = entry.Id })];
            return null;
        }

        private async Task OpenRowAsync(SmartCloudRow row)
        {
            if (row.IsFile && row.Entry is { } entry && CurrentFolder is { } parent)
                await PreviewActivatedFileAsync(parent, _trail, entry);
            else if (await ResolveRowTrailAsync(row) is { } trail)
            {
                Navigate(trail);
                if (trail[^1].Folder is { } folder)
                    NoteRecent(folder, trail, null);
            }
        }

        private async void Row_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: SmartCloudRow row })
            {
                e.Handled = true;
                await OpenRowAsync(row);
            }
        }

        private async void List_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && sender is ListViewBase { SelectedItem: SmartCloudRow row })
            {
                e.Handled = true;
                await OpenRowAsync(row);
            }
        }

        private void NewWindow() => NewWindow(_connection, _trail);


        private void Filter_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
        {
            if (!_started || _closed || sender.Text.Trim() == _filter)
                return;
            _filter = sender.Text.Trim();
            if (CurrentFolder is null)
                RenderDrives();
            else
                RenderFolder(force: true);
        }

        private void Filter_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (_dialog is not null)
                return;
            e.Handled = true;
            ShowRibbonPage(null, null);
            LocationFilter.Focus(FocusState.Keyboard);
            if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is TextBox editor)
                editor.SelectAll();
        }

        private void Filter_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape)
                return;
            e.Handled = true;
            LocationFilter.Text = string.Empty;
        }

        private void Back_Click(object sender, RoutedEventArgs e) => Back();
        private void Forward_Click(object sender, RoutedEventArgs e) => Forward();
        private void Up_Click(object sender, RoutedEventArgs e) => Up();
        private void NewWindow_Click(object sender, RoutedEventArgs e) => NewWindow();
        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, RetryButton))
                _retry?.Invoke();
            else
                QueueRefresh();
        }
        private void Back_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Back(); }
        private void Forward_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Forward(); }
        private void Up_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Up(); }
        private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; QueueRefresh(); }
        private void NewWindow_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (_dialog is not null)
                return;
            e.Handled = true;
            NewWindow();
        }

        private void Developer_Click(object sender, RoutedEventArgs e)
        {
            var enabled = DeveloperButton.IsChecked == true;
            DeveloperPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            DeveloperPanel.IsExpanded = enabled;
            UpdateDiagnostics();
        }
    }
}
