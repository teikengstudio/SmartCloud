using System.Buffers;
using Microsoft.Windows.Storage.Pickers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartCloud.Client;
using Windows.ApplicationModel.DataTransfer;
using Forms = System.Windows.Forms;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private const string ShortcutFormat = "SmartCloud.Shortcut.v1";
    private static (CutSelection Source, SmartCloudCrumb[] Trail)? _shortcutSource;

    private Task PinCurrentAsync()
    {
        if (ActiveRow is { } row && CanPinQuickAccess(row)) return PinQuickAccessAsync(row);
        if (CurrentFolder is { } folder) PinQuickAccess(folder, _trail, null);
        return Task.CompletedTask;
    }

    private async Task PasteShortcutAsync()
    {
        if (!TryTransfer(out var connection, out _) || _navigation is not { } navigation) return;
        if (_shortcutSource is not { } pending || pending.Source.Connection != connection)
        {
            ShowNotice("请先在 SmartCloud 中复制或剪切项目。");
            return;
        }
        var (source, trail) = pending;
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(ShortcutFormat) || await data.GetDataAsync(ShortcutFormat).AsTask(navigation.Token) is not string marker || marker != source.Ticket)
            {
                ShowNotice("请先在 SmartCloud 中复制或剪切项目。");
                return;
            }
            if (connection != _connection || navigation != _navigation || _closed) return;
            var before = connection.Content.Cached(source.Folder);
            if (before is null || !Listed(before, source.Entries))
            {
                ShowNotice("SmartCloudEntryChanged");
                return;
            }
            foreach (var entry in source.Entries)
            {
                if (entry.IsFolder)
                {
                    var child = source.Folder with { FolderId = entry.Id };
                    PinQuickAccess(child, [.. trail, new(entry.Name, child)], null);
                }
                else PinQuickAccess(source.Folder, trail, entry);
            }
        }
        catch (OperationCanceledException) when (navigation != _navigation || _closed) { }
        catch (Exception ex)
        {
            connection.Record("Paste shortcut", ex);
            if (navigation == _navigation && !_closed) ShowNotice("SmartCloudOperationFailed");
        }
    }

    private Task DownloadPickedFilesAsync()
    {
        if (!TryTransfer(out var connection, out var folder) || _navigation is not { } navigation) return Task.CompletedTask;
        var entries = SelectedEntries();
        return entries.Length > 0 && entries.All(entry => !entry.IsFolder)
            ? DownloadFilesAsync(connection, folder, entries, navigation) : Task.CompletedTask;
    }

    private async Task DownloadFilesAsync(SmartCloudConnection connection, CloudFolder folder, CloudEntry[] entries,
        CancellationTokenSource navigation)
    {
        if (!StillSelected() || _transferInProgress || _dialog is not null || WindowHandle == IntPtr.Zero) return;
        var token = navigation.Token;
        if (token.IsCancellationRequested) return;
        string error = "无法下载文件。";
        void Retry() => _ = DownloadFilesAsync(connection, folder, entries, navigation);
        _transferInProgress = true;
        try
        {
            UpdateContextualRibbonCommands();
            var choice = await ChooseDownloadAsync(entries.Length);
            if (choice == DownloadChoice.Cancel || token.IsCancellationRequested || !StillSelected()) return;
            if (choice != DownloadChoice.SaveAs)
            {
                if (entries.Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
                {
                    ShowNotice("快速下载无法同时保存同名文件。请分别下载，或分别另存为不同的文件名。");
                    return;
                }
                await QuickDownloadAsync(connection, folder, entries, token, choice == DownloadChoice.QuickOpen, StillSelected, Retry);
                return;
            }

            error = "无法保存文件。下载不会覆盖现有文件。";
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WindowHandle);
            string? savePath = null;
            string? directory;
            if (entries.Length == 1)
            {
                // The WinUI Save picker probes creation itself and never returns a read-only location.
                // Let the app handle that error after it has a verified cache copy.
                using var picker = new Forms.SaveFileDialog
                {
                    InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                    FileName = entries[0].Name,
                    CheckWriteAccess = false,
                    OverwritePrompt = false,
                    AddExtension = false,
                };
                savePath = picker.ShowDialog(new SaveDialogOwner(WindowHandle)) == Forms.DialogResult.OK ? picker.FileName : null;
                directory = Path.GetDirectoryName(savePath);
            }
            else
            {
                var picker = new FolderPicker(windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
                directory = (await picker.PickSingleFolderAsync().AsTask(token))?.Path;
            }
            if (string.IsNullOrEmpty(directory) || token.IsCancellationRequested || !StillSelected()) return;

            List<string>? cachedPaths = null;
            int savedCount = 0;

            await RunTaskAsync(connection, "Download files", async (task, ct) =>
            {
                CloudContent.ValidateLocalDirectory(directory, create: false);
                var destinations = new string[entries.Length];
                var names = entries.Length > 1 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
                var invalid = Path.GetInvalidFileNameChars();
                for (int i = 0; i < entries.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = savePath is null ? entries[i].Name : Path.GetFileName(savePath);
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name[^1] is ' ' or '.' ||
                        name.IndexOfAny(invalid) >= 0)
                        throw new ArgumentException("The save name is not valid.");
                    if (names?.Add(name) == false) throw new IOException("The selection has duplicate save names.");
                    destinations[i] = savePath ?? Path.Combine(directory, name);
                    RequireUnusedDownloadPath(destinations[i]);
                }

                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    var path = await connection.Content.GetLocalPathAsync(folder, entry, ct, TransferProgress(task, "下载", entry.Name, ct))
                        .ConfigureAwait(false);
                    if (await TrySaveDownloadAsync(path, directory, destinations[i], ct).ConfigureAwait(false)) savedCount++;
                    else (cachedPaths ??= []).Add(path);
                }
                ct.ThrowIfCancellationRequested();
                // A fallback completes in the cache, never by launching the file or opening the rejected folder.
                task?.SetOpenDirectory(cachedPaths is null ? directory : Path.GetDirectoryName(cachedPaths[0])!);
            }, token, retry: Retry, error: error, subject: entries.Length == 1 ? entries[0].Name : null);

            if (cachedPaths is not null && StillHere())
            {
                string saved = savedCount == 0 ? "" : $"\n另有 {savedCount} 个文件已保存到：{directory}";
                Notify(DesktopNoticeKind.FilesChanged, "所选位置不可写，以下文件已保存到缓存",
                    $"{string.Join('\n', cachedPaths)}{saved}");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            connection.Record("Download picker", ex);
            if (StillHere()) ShowNotice(error, StillSelected() ? Retry : null);
        }
        finally
        {
            _transferInProgress = false;
            if (!_closed) UpdateContextualRibbonCommands();
        }

        bool StillHere() => !_closed && navigation == _navigation && connection == _connection && CurrentFolder == folder;
        bool StillSelected() => StillHere() && SelectedEntries().ToHashSet().SetEquals(entries);
    }

    private enum DownloadChoice { Cancel, Quick, QuickOpen, SaveAs }

    private sealed class SaveDialogOwner(nint handle) : Forms.IWin32Window
    {
        public nint Handle { get; } = handle;
    }

    private async Task<DownloadChoice> ChooseDownloadAsync(int count)
    {
        if (XamlRoot is not { } root) return DownloadChoice.Cancel;
        var saveAs = new Button { Content = "另存为" };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = $"选择 {count} 个文件的下载方式。" });
        content.Children.Add(saveAs);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ActualTheme,
            Title = "下载文件",
            Content = content,
            PrimaryButtonText = "快速下载",
            SecondaryButtonText = "快速下载并打开",
            CloseButtonText = "取消",
        };
        bool save = false;
        saveAs.Click += (_, _) =>
        {
            if (save) return;
            save = true;
            dialog.Hide();
        };
        _dialog = dialog;
        try
        {
            return (await dialog.ShowAsync()) switch
            {
                ContentDialogResult.Primary => DownloadChoice.Quick,
                ContentDialogResult.Secondary => DownloadChoice.QuickOpen,
                _ => save ? DownloadChoice.SaveAs : DownloadChoice.Cancel,
            };
        }
        finally { _dialog = null; }
    }

    private async Task QuickDownloadAsync(SmartCloudConnection connection, CloudFolder folder, CloudEntry[] entries,
        CancellationToken token, bool open, Func<bool> stillHere, Action retry)
    {
        // Hold the exact preview files through handoff: another preview can replace a same-name path.
        var files = open ? new List<(string Path, FileStream ReadLock)>(entries.Length) : null;
        CancellationToken transferToken = default;
        try
        {
            bool completed = await RunTaskAsync(connection, "Download files", async (task, ct) =>
            {
                transferToken = ct;
                string? directory = null;
                foreach (var entry in entries)
                {
                    var path = await connection.Content.GetPreviewPathAsync(folder, entry, ct,
                        TransferProgress(task, "下载", entry.Name, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    directory = Path.GetDirectoryName(path)!;
                    if (files is not null)
                    {
                        CloudContent.ValidateLocalDirectory(directory, create: false);
                        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("The preview path no longer names a regular file.");
                        files.Add((path, File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)));
                    }
                }
                ct.ThrowIfCancellationRequested();
                // The completion button may be clicked much later, after a preview has replaced a file.
                if (directory is not null) task?.SetOpenDirectory(directory);
            }, token, retry: retry, error: "无法快速下载文件。", subject: entries.Length == 1 ? entries[0].Name : null);

            if (!completed || files is null || !stillHere() || token.IsCancellationRequested || transferToken.IsCancellationRequested) return;
            bool openFailed = false;
            foreach (var (path, readLock) in files)
            {
                if (!stillHere() || token.IsCancellationRequested || transferToken.IsCancellationRequested) break;
                try { DesktopFileOpen.OpenOrReveal(path); }
                catch (Exception ex)
                {
                    connection.Record("Open downloaded file", ex);
                    openFailed = true;
                }
                finally { readLock.Dispose(); }
            }
            if (openFailed && stillHere()) ShowNotice("文件已下载，但无法打开或在文件资源管理器中显示。");
        }
        finally
        {
            if (files is not null)
                foreach (var (_, readLock) in files) readLock.Dispose();
        }
    }

    private static void RequireUnusedDownloadPath(string destination)
    {
        // Unlike Path.Exists, this does not turn an inaccessible destination into a missing one.
        try { File.GetAttributes(destination); }
        catch (FileNotFoundException) { return; }
        throw new IOException("The save destination already exists.");
    }

    private static async Task<bool> TrySaveDownloadAsync(string source, string directory, string destination, CancellationToken ct)
    {
        const int accessDenied = unchecked((int)0x80070005), writeProtected = unchecked((int)0x80070013);
        ct.ThrowIfCancellationRequested();
        CloudContent.ValidateLocalDirectory(directory, create: false);
        RequireUnusedDownloadPath(destination);
        CloudContent.ValidateLocalDirectory(Path.GetDirectoryName(source)!, create: false);
        if ((File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("The cached download is no longer a regular file.");
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);

        // Copy to the destination volume before publishing, so cancellation never leaves a partial file at the chosen path.
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        bool ownsTemp = false;
        bool writingDestination = false;
        byte[]? buffer = null;
        try
        {
            writingDestination = true;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
            {
                ownsTemp = true;
                buffer = ArrayPool<byte>.Shared.Rent(65536);
                while (true)
                {
                    writingDestination = false;
                    // Source reads must not turn into a destination fallback, even on access denied.
                    int count = await input.ReadAsync(buffer.AsMemory(0, 65536), ct).ConfigureAwait(false);
                    writingDestination = true;
                    if (count == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
            }
            writingDestination = false;
            ct.ThrowIfCancellationRequested();
            CloudContent.ValidateLocalDirectory(directory, create: false);
            if ((File.GetAttributes(temporary) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The temporary download is no longer a regular file.");
            ct.ThrowIfCancellationRequested();
            writingDestination = true;
            File.Move(temporary, destination, overwrite: false);
            ownsTemp = false;
            return true;
        }
        catch (Exception ex) when (writingDestination &&
            (ex is UnauthorizedAccessException || ex is IOException && ex.HResult is accessDenied or writeProtected))
        {
            ct.ThrowIfCancellationRequested();
            // Access denied can also mask a directory replacement or a collision during the move.
            CloudContent.ValidateLocalDirectory(directory, create: false);
            RequireUnusedDownloadPath(destination);
            ct.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            if (ownsTemp)
            {
                try
                {
                    CloudContent.ValidateLocalDirectory(directory, create: false);
                    if ((File.GetAttributes(temporary) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0)
                        File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
    }

    private async Task TransferToAsync(bool copy)
    {
        if (!TryTransfer(out var connection, out var source) || _navigation is not { } navigation) return;
        var entries = SelectedEntries();
        if (entries.Length == 0 || copy && entries.Any(entry => entry.IsFolder)) return;
        if (copy && !_workspace.AllowPlainFtp) { ShowNotice("SmartCloudFtpDisabled"); return; }
        _transferInProgress = true;
        UpdateContextualRibbonCommands();
        try
        {
            var list = new ListView { MaxHeight = 260, SelectionMode = ListViewSelectionMode.Single, DisplayMemberPath = "Label", IsItemClickEnabled = true };
            var path = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var up = new Button { Content = "上一级" };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var trail = new Stack<CloudFolder>();
            var crumbs = new Stack<string>();
            bool loading = false;
            var roots = connection.Drives(source.AccountId).Select(drive => new Destination(drive.Name, Root(drive))).ToArray();
            void AtRoots() { path.Text = "选择此账户的云盘"; list.ItemsSource = roots; up.IsEnabled = false; error.Text = ""; }
            AtRoots();
            list.ItemClick += async (_, args) => { if (args.ClickedItem is Destination dest) await ReadChildrenAsync(dest.Folder, dest.Label, push: true); };
            up.Click += async (_, _) =>
            {
                if (loading || trail.Count == 0) return;
                trail.Pop(); crumbs.Pop();
                if (trail.TryPeek(out var previous)) await ReadChildrenAsync(previous, crumbs.Peek(), push: false);
                else AtRoots();
            };
            var content = new StackPanel { Spacing = 7, Children = { path, up, list, error } };
            var result = await ShowDialogAsync(copy ? "复制到" : "移动到", content, "选择当前文件夹");
            if (result != ContentDialogResult.Primary || loading || error.Text.Length != 0 || _closed || navigation != _navigation || connection != _connection) return;
            if (!trail.TryPeek(out var destination)) { ShowNotice("请先打开目标云盘或文件夹。"); return; }
            if (destination == source || !copy && entries.Any(entry => entry.IsFolder && trail.Contains(source with { FolderId = entry.Id })))
            {
                ShowNotice("SmartCloudInvalidMove");
                return;
            }
            if (!copy)
            {
                await MoveAsync(connection, new CutSelection(string.Empty, connection, source, entries, FolderPath(_trail)),
                    destination, trail.Reverse().ToArray());
                return;
            }
            await CopyIntoCloudAsync(connection, destination, entries.Select(entry => entry.Name).ToArray(),
                (index, task, ct) => DownloadToCacheAsync(connection, source, entries[index], task, ct), navigation.Token, async ct =>
                {
                    var before = await connection.Content.RefreshAsync(source, ct).ConfigureAwait(false);
                    if (!Listed(before, entries)) throw new IOException("The copy source changed.");
                });

            async Task ReadChildrenAsync(CloudFolder folder, string label, bool push)
            {
                if (loading || _closed || navigation != _navigation) return;
                loading = true;
                list.ItemsSource = null;
                if (!push) path.Text = string.Join(" › ", crumbs.Reverse());
                list.IsEnabled = up.IsEnabled = false;
                error.Text = "正在读取…";
                try
                {
                    IReadOnlyList<CloudEntry>? rows = null;
                    await connection.RunAsync(async ct => rows = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false), navigation.Token);
                    if (navigation != _navigation || _dialog is null || _closed || rows is null) return;
                    if (push) { trail.Push(folder); crumbs.Push(label); }
                    path.Text = string.Join(" › ", crumbs.Reverse());
                    list.ItemsSource = rows.Where(item => item.IsFolder && !trail.Contains(folder with { FolderId = item.Id }))
                        .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).Select(item => new Destination(item.Name, folder with { FolderId = item.Id })).ToArray();
                    error.Text = "";
                }
                catch (OperationCanceledException) when (navigation != _navigation || _closed) { }
                catch (Exception ex) { connection.Record("Transfer destination", ex); error.Text = "无法读取此文件夹。"; }
                finally { loading = false; list.IsEnabled = true; up.IsEnabled = trail.Count != 0; }
            }
        }
        finally
        {
            _transferInProgress = false;
            UpdateContextualRibbonCommands();
        }
    }

    public sealed record Destination(string Label, CloudFolder Folder);
}
