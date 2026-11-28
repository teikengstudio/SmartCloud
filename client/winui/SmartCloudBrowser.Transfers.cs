// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SmartCloud.Client;
using SmartCloud.Protocol;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SmartCloud.Desktop
{
    public sealed partial class SmartCloudBrowser
    {
        private const string CutFormat = "SmartCloud.Move.v1";
        private sealed record CutSelection(string Ticket, SmartCloudConnection Connection, CloudFolder Folder, CloudEntry[] Entries,
            CloudFolder[] SourcePath, string[]? LocalPaths = null);
        private static CutSelection? _cut;

        private CloudEntry[] SelectedEntries() => FilesList.SelectedItems.OfType<SmartCloudRow>()
            .Select(row => row.Entry).OfType<CloudEntry>().ToArray();

        private bool TryTransfer([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SmartCloudConnection? connection, out CloudFolder folder)
        {
            connection = _connection;
            folder = CurrentFolder.GetValueOrDefault();
            return !_closed && !_transferInProgress && connection is not null && CurrentFolder.HasValue;
        }

        private static bool Listed(IReadOnlyList<CloudEntry> snapshot, CloudEntry[] entries) => entries.All(snapshot.Contains);

        private async Task<List<IStorageItem>> ExportAsync(SmartCloudConnection connection, CloudFolder address, CloudEntry[] entries, DesktopTask? task, CancellationToken ct)
        {
            var result = new List<IStorageItem>(entries.Length);
            foreach (var entry in entries)
            {
                var path = await DownloadToCacheAsync(connection, address, entry, task, ct).ConfigureAwait(false);
                result.Add(await StorageFile.GetFileFromPathAsync(path).AsTask(ct).ConfigureAwait(false));
            }
            return result;
        }

        private async Task CopyAsync(CloudEntry[] entries, bool cut)
        {
            if (!TryTransfer(out var connection, out var folder) || entries.Length == 0)
                return;
            if (!cut && entries.Any(e => e.IsFolder))
            {
                ShowNotice("SmartCloudFilesOnly");
                return;
            }
            _transferInProgress = true;
            UpdateContextualRibbonCommands();
            var trail = _trail;
            try
            {
                List<IStorageItem>? items = null;
                if (entries.All(e => !e.IsFolder) && !await RunTaskAsync(connection, "Copy files", async (task, ct) =>
                    items = await ExportAsync(connection, folder, entries, task, ct).ConfigureAwait(false), _lifetime.Token))
                    return;
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                if (items is not null)
                    package.SetStorageItems(items, true);
                var selection = new CutSelection(Guid.NewGuid().ToString("N"), connection, folder, entries, FolderPath(trail),
                    items?.Select(item => item.Path).ToArray());
                package.SetData(ShortcutFormat, selection.Ticket);
                if (cut)
                    package.SetData(CutFormat, selection.Ticket);
                Clipboard.SetContent(package);
                _shortcutSource = (selection, trail);
                _cut = cut ? selection : null;
                if (!cut)
                    Clipboard.Flush();
            }
            catch (Exception ex)
            {
                connection.Record("Clipboard", ex);
                if (!_closed)
                    ShowNotice("SmartCloudOperationFailed");
            }
            finally
            {
                _transferInProgress = false;
                UpdateContextualRibbonCommands();
            }
        }

        private async Task PasteAsync()
        {
            if (!TryTransfer(out var connection, out var folder))
                return;
            var token = _navigation?.Token ?? _lifetime.Token;
            _transferInProgress = true;
            UpdateContextualRibbonCommands();
            try
            {
                var clipboard = Clipboard.GetContent();
                var selection = _cut;
                if (selection is not null && clipboard.Contains(CutFormat) &&
                    await clipboard.GetDataAsync(CutFormat).AsTask(token) is string ticket && ticket == selection.Ticket && _cut == selection)
                {
                    if (token.IsCancellationRequested || connection != _connection)
                        return;
                    if (selection.Connection == connection && selection.Folder.AccountId == folder.AccountId)
                    {
                        await MoveAsync(connection, selection, folder, FolderPath(_trail));
                        return;
                    }
                }

                var cloud = _shortcutSource?.Source;
                var cloudPaths = cloud?.LocalPaths is { } paths && clipboard.Contains(ShortcutFormat) &&
                    await clipboard.GetDataAsync(ShortcutFormat).AsTask(token) is string copyTicket && copyTicket == cloud.Ticket &&
                    _shortcutSource?.Source == cloud ? paths : null;
                await ImportAsync(connection, folder, clipboard, token, cloudPaths);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                connection.Record("Paste", ex);
                if (!_closed && !token.IsCancellationRequested)
                    ShowNotice("SmartCloudOperationFailed");
            }
            finally
            {
                _transferInProgress = false;
                UpdateContextualRibbonCommands();
            }
        }

        private async Task<bool> ImportAsync(SmartCloudConnection connection, CloudFolder folder, DataPackageView data,
            CancellationToken token, string[]? cloudPaths = null)
        {
            if (!data.Contains(StandardDataFormats.StorageItems))
            {
                ShowNotice("SmartCloudFilesOnly");
                return false;
            }
            if (!_workspace.AllowPlainFtp)
            {
                ShowNotice("SmartCloudFtpDisabled");
                return false;
            }
            var items = await data.GetStorageItemsAsync().AsTask(token);
            if (token.IsCancellationRequested || connection != _connection)
                return false;
            if (items.Count == 0 || items.Any(item => item is not StorageFile || string.IsNullOrEmpty(item.Path)))
            {
                ShowNotice("SmartCloudFilesOnly");
                return false;
            }
            var paths = items.Select(item => item.Path).ToArray();
            if (cloudPaths is not null && paths.SequenceEqual(cloudPaths, StringComparer.Ordinal))
                return await CopyIntoCloudAsync(connection, folder, paths.Select(path => Path.GetFileName(path)!).ToArray(),
                    (index, _, _) => Task.FromResult(paths[index]), _lifetime.Token);

            return await RunTaskAsync(connection, "Upload files", async (task, ct) =>
            {
                try
                {
                    foreach (var path in paths)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_workspace.AllowPlainFtp) throw new InvalidOperationException();
                        await UploadFromPathAsync(connection, folder, path, task, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await RefreshAfterMutationAsync(connection, folder, ct).ConfigureAwait(false);
                }
            }, _lifetime.Token);
        }

        private static CloudFolder[] FolderPath(SmartCloudCrumb[] trail) => trail.Where(crumb => crumb.Folder.HasValue)
            .Select(crumb => crumb.Folder.GetValueOrDefault()).ToArray();

        private async Task MoveAsync(SmartCloudConnection connection, CutSelection selection, CloudFolder destination,
            CloudFolder[] destinationPath)
        {
            var source = selection.Folder;
            if (source == destination)
                return;
            if (selection.Entries.Any(entry => entry.IsFolder && destinationPath.Any(folder => folder.FolderId == entry.Id)))
            {
                ShowNotice("SmartCloudInvalidMove");
                return;
            }
            if (_cut == selection)
                _cut = null;
            var result = await RunMoveMutationAsync(connection, source, destination, selection.Entries, destinationPath, "Move items");
            if (result is { } moved)
                RecordOperation(connection, source.AccountId,
                    new MoveOperation(moved.Session, destination, source, moved.Entries, destinationPath, selection.SourcePath));
        }

        private async Task<(CloudEntry[] Entries, SmartCloudSession Session)?> RunMoveMutationAsync(SmartCloudConnection connection,
            CloudFolder source, CloudFolder destination, CloudEntry[] entries, CloudFolder[] destinationPath, string operation,
            SmartCloudSession? expectedSession = null)
        {
            if (source == destination || source.AccountId != destination.AccountId)
                return null;
            SmartCloudSession? session = null;
            CloudEntry[]? moved = null;
            bool success = await RunAsync(connection, operation, async ct =>
            {
                session = await MutationSessionAsync(connection, source.AccountId, expectedSession, ct).ConfigureAwait(false);
                if (entries.Any(entry => entry.IsFolder))
                    await VerifyMovePathAsync(connection, destination, destinationPath, entries, ct).ConfigureAwait(false);
                var before = await connection.Content.RefreshAsync(source, ct).ConfigureAwait(false);
                var targets = await connection.Content.RefreshAsync(destination, ct).ConfigureAwait(false);
                foreach (var entry in entries)
                {
                    if (!before.Contains(entry) || before.Count(row => SameIdentity(row, entry)) != 1 ||
                        before.Count(row => StringComparer.OrdinalIgnoreCase.Equals(row.Name, entry.Name)) != 1 ||
                        targets.Any(row => SameIdentity(row, entry) || StringComparer.OrdinalIgnoreCase.Equals(row.Name, entry.Name)))
                        throw new IOException("The move source changed or the destination contains a conflicting item.");
                }
                IReadOnlyList<CloudEntry>? remaining = null;
                IReadOnlyList<CloudEntry>? received = null;
                try
                {
                    foreach (var entry in entries)
                    {
                        if (entry.IsFolder)
                            await connection.Catalog.MoveFolderAsync(source.AccountId, entry.Id, destination.FolderId, destination.DiskId, ct).ConfigureAwait(false);
                        else
                            await connection.Catalog.MoveFileAsync(source.AccountId, entry.Id, destination.FolderId, destination.DiskId, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    remaining = await RefreshAfterMutationAsync(connection, source, ct).ConfigureAwait(false);
                    received = await RefreshAfterMutationAsync(connection, destination, ct).ConfigureAwait(false);
                }
                if (remaining is null || received is null)
                    throw new IOException("The move could not be confirmed.");
                moved = new CloudEntry[entries.Length];
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    var row = received.SingleOrDefault(row => SameIdentity(row, entry));
                    if (remaining.Any(row => SameIdentity(row, entry)) || row is null || row.Name != entry.Name ||
                        received.Count(row => StringComparer.OrdinalIgnoreCase.Equals(row.Name, entry.Name)) != 1)
                        throw new IOException("The move could not be confirmed.");
                    moved[i] = row;
                }
            }, _lifetime.Token);
            return success && moved is not null && session is not null ? (moved, session) : null;
        }

        private static async Task VerifyMovePathAsync(SmartCloudConnection connection, CloudFolder destination,
            CloudFolder[] path, CloudEntry[] entries, CancellationToken ct)
        {
            if (path.Length == 0 || path[0] != (destination with { FolderId = 0 }) || path[^1] != destination)
                throw new IOException("The destination folder path could not be verified.");
            for (int i = 1; i < path.Length; i++)
            {
                var child = path[i];
                if (child.FolderId <= 0 || child.AccountId != destination.AccountId || child.DiskId != destination.DiskId ||
                    entries.Any(entry => entry.IsFolder && entry.Id == child.FolderId))
                    throw new IOException("The destination folder path is no longer safe to move into.");
                var listing = await connection.Content.RefreshAsync(path[i - 1], ct).ConfigureAwait(false);
                if (listing.Count(entry => entry.IsFolder && entry.Id == child.FolderId) != 1)
                    throw new IOException("The destination folder path changed.");
            }
        }

        private async Task DeleteAsync(CloudEntry[] entries)
        {
            if (!TryTransfer(out var connection, out var folder) || entries.Length == 0)
                return;
            var navigation = _navigation;
            if (await ShowDialogAsync("删除项目", new TextBlock { Text = $"从云盘删除这 {entries.Length} 个项目？此操作无法撤销。", TextWrapping = TextWrapping.Wrap }, "删除") != ContentDialogResult.Primary ||
                _closed || navigation != _navigation || !TryTransfer(out var active, out var current) || active != connection || current != folder)
                return;
            _transferInProgress = true;
            UpdateContextualRibbonCommands();
            try
            {
                await RunAsync(connection, "Delete items", async ct =>
                {
                    var before = entries.Any(entry => entry.IsFolder)
                        ? await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false)
                        : connection.Content.Cached(folder);
                    if (before is null || !Listed(before, entries))
                        throw new InvalidOperationException();
                    try
                    {
                        foreach (var entry in entries)
                        {
                            if (entry.IsFolder)
                                await connection.Catalog.DeleteFolderAsync(folder.AccountId, entry.Id, ct).ConfigureAwait(false);
                            else
                                await connection.Content.DeleteFileAsync(folder, entry, ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        await RefreshAfterMutationAsync(connection, folder, ct).ConfigureAwait(false);
                    }
                }, _lifetime.Token);
            }
            finally
            {
                _transferInProgress = false;
                UpdateContextualRibbonCommands();
            }
        }

        private static async Task<IReadOnlyList<CloudEntry>?> RefreshAfterMutationAsync(SmartCloudConnection connection, CloudFolder folder, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return null;
            try
            {
                return await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                connection.Record("Read after write", ex);
                return null;
            }
        }

        private bool CanDrop(DragEventArgs e) => !_closed && !_transferInProgress && _connection is not null &&
            _workspace.AllowPlainFtp && e.DataView.Contains(StandardDataFormats.StorageItems) &&
            (e.AllowedOperations & DataPackageOperation.Copy) != 0;

        private void Folder_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = CanDrop(e) ? DataPackageOperation.Copy : DataPackageOperation.None;
            e.Handled = true;
        }

        private async void Folder_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (!CanDrop(e) || !TryTransfer(out var connection, out var current))
                return;
            var folder = sender is FrameworkElement { DataContext: SmartCloudRow { Entry: { IsFolder: true } entry } }
                ? new CloudFolder(current.AccountId, current.DiskId, entry.Id)
                : current;
            var token = _navigation?.Token ?? _lifetime.Token;
            e.AcceptedOperation = DataPackageOperation.None;
            var deferral = e.GetDeferral();
            _transferInProgress = true;
            UpdateContextualRibbonCommands();
            try
            {
                if (await ImportAsync(connection, folder, e.DataView, token))
                    e.AcceptedOperation = DataPackageOperation.Copy;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                connection.Record("Drop files", ex);
                if (!_closed && !token.IsCancellationRequested)
                    ShowNotice("SmartCloudOperationFailed");
            }
            finally
            {
                _transferInProgress = false;
                UpdateContextualRibbonCommands();
                deferral.Complete();
            }
        }

        private async void FileRow_DragStarting(UIElement sender, DragStartingEventArgs e)
        {
            if (!TryTransfer(out var connection, out var folder) || sender is not FrameworkElement { DataContext: SmartCloudRow { IsFile: true, Entry: { } entry } })
            {
                e.Cancel = true;
                return;
            }
            var entries = FilesList.SelectedItems.Contains(((FrameworkElement)sender).DataContext) ? SelectedEntries() : [entry];
            if (entries.Any(item => item.IsFolder))
            {
                e.Cancel = true;
                ShowNotice("SmartCloudFilesOnly");
                return;
            }
            var deferral = e.GetDeferral();
            try
            {
                List<IStorageItem>? items = null;
                var token = _navigation?.Token ?? _lifetime.Token;
                if (!await RunTaskAsync(connection, "Prepare drag", async (task, ct) =>
                    items = await ExportAsync(connection, folder, entries, task, ct).ConfigureAwait(false), token) || items is null)
                {
                    e.Cancel = true;
                    return;
                }
                e.AllowedOperations = DataPackageOperation.Copy;
                e.Data.RequestedOperation = DataPackageOperation.Copy;
                e.Data.SetStorageItems(items, true);
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                connection.Record("Prepare drag", ex);
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void FileRow_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
        {
            if (e.Handled || sender is not FrameworkElement { DataContext: SmartCloudRow { Entry: not null } row } target)
                return;
            ShowFileRowMenu(target, row, e);
        }

        private void ShowFileRowMenu(FrameworkElement target, SmartCloudRow row, ContextRequestedEventArgs e)
        {
            if (_closed)
                return;
            if (!FilesList.SelectedItems.Contains(row))
            {
                FilesList.SelectedItems.Clear();
                FilesList.SelectedItems.Add(row);
            }
            var entries = SelectedEntries();
            var canTransfer = TryTransfer(out _, out _);
            var hasEntries = canTransfer && entries.Length > 0;
            var menu = new MenuFlyout();
            if (entries.Length == 1)
            {
                AddOpenRowCommands(menu, row);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            AddMenu(menu, "Cut", Symbol.Cut, () => CopyAsync(entries, cut: true), hasEntries, "Ctrl+X");
            AddMenu(menu, "Copy", Symbol.Copy, () => CopyAsync(entries, cut: false), hasEntries && entries.All(item => !item.IsFolder), "Ctrl+C");
            if (hasEntries && entries.All(item => !item.IsFolder))
                AddMenu(menu, "下载…", Symbol.Download, DownloadPickedFilesAsync);
            menu.Items.Add(new MenuFlyoutSeparator());
            if (entries.Length == 1)
            {
                AddMenu(menu, "创建快捷方式", Symbol.Link, () => PinQuickAccessAsync(row), CanPinQuickAccess(row));
                AddMenu(menu, IsQuickAccessPinned(row) ? "从快速访问取消固定" : "固定到快速访问", Symbol.Pin, () => ToggleQuickAccessAsync(row), CanPinQuickAccess(row));
            }
            AddMenu(menu, "Delete", Symbol.Delete, () => DeleteAsync(entries), hasEntries, "Delete");
            if (entries.Length == 1)
            {
                AddMenu(menu, "Rename", Symbol.Edit, () => RenameEntryAsync(entries[0]), hasEntries, "F2");
                menu.Items.Add(new MenuFlyoutSeparator());
                AddMenu(menu, "属性", Symbol.Document, () => ShowPropertiesAsync(row), shortcut: "Alt+Enter");
            }
            ShowMenu(menu, target, e);
        }

        private void FilesList_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
        {
            if (_closed || e.Handled)
                return;
            var target = ContextTarget(sender, e);
            if (target is SelectorItem { Content: SmartCloudRow { Entry: not null } row } item)
            {
                ShowFileRowMenu(item, row, e);
                return;
            }
            if (target != sender)
                return;
            var menu = new MenuFlyout();
            menu.Items.Add(ViewMenu());
            menu.Items.Add(SortMenu());
            menu.Items.Add(GroupMenu());
            AddMenu(menu, "Refresh", Symbol.Refresh, RefreshAsync, shortcut: "F5");
            menu.Items.Add(new MenuFlyoutSeparator());
            AddMenu(menu, "自定义文件夹…", Symbol.Setting, ShowViewOptionsAsync);
            menu.Items.Add(new MenuFlyoutSeparator());
            AddMenu(menu, "Paste", Symbol.Paste, PasteAsync, TryTransfer(out _, out _), "Ctrl+V");
            AddMenu(menu, "粘贴快捷方式", Symbol.Link, PasteShortcutAsync, _shortcutSource is { } pending && pending.Source.Connection == _connection);
            if (UndoLabel is { } undo)
                AddMenu(menu, undo, Symbol.Undo, UndoOperationAsync, CanUndoOperation, "Ctrl+Z");
            if (RedoLabel is { } redo)
                AddMenu(menu, redo, Symbol.Redo, RedoOperationAsync, CanRedoOperation, "Ctrl+Y");
            menu.Items.Add(new MenuFlyoutSeparator());
            AddMenu(menu, "SmartCloudNewFolder", Symbol.NewFolder, CreateFolderAsync);
            AddMenu(menu, "属性", Symbol.Document, () => ShowPropertiesAsync(null));
            ShowMenu(menu, FilesList, e);
        }

        private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateRibbonSelection();
            UpdateStatus();
        }

        private bool CanUseTransferShortcut()
        {
            if (CurrentFolder is null || _dialog is not null || XamlRoot is not { } root)
                return false;
            var focused = FocusManager.GetFocusedElement(root);
            return focused is not TextBox && !ReferenceEquals(focused, Diagnostics);
        }

        private async void Copy_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!CanUseTransferShortcut())
                return;
            e.Handled = true;
            await CopyAsync(SelectedEntries(), cut: false);
        }

        private async void Cut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!CanUseTransferShortcut())
                return;
            e.Handled = true;
            await CopyAsync(SelectedEntries(), cut: true);
        }

        private async void Paste_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!CanUseTransferShortcut())
                return;
            e.Handled = true;
            await PasteAsync();
        }

        private async void Delete_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!CanUseTransferShortcut())
                return;
            e.Handled = true;
            await DeleteAsync(SelectedEntries());
        }
    }
}
