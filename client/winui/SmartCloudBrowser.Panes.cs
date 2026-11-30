using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartCloud.Client;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private SmartCloudRow? _paneRow;
    private string? _paneTitle;

    private Task ToggleDetailsPaneAsync()
    {
        DetailsSplit.IsPaneOpen = !DetailsSplit.IsPaneOpen;
        _paneTitle = null;
        UpdateInfoPane();
        return Task.CompletedTask;
    }

    private void UpdateInfoPane()
    {
        if (!DetailsSplit.IsPaneOpen) return;
        var row = ActiveRow;
        var title = InFolder ? _trail[^1].Label : L("ThisPC");
        if (_paneTitle == title && Equals(_paneRow, row)) return;
        _paneRow = row;
        _paneTitle = title;
        var children = InfoPaneContent.Children;
        children.Clear();
        children.Add(new TextBlock { Text = "详细信息", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (row is null)
        {
            children.Add(new TextBlock { Text = "选择一个项目。" });
            return;
        }
        if (ShellFileIcons.GetImage(row.Label, !row.IsFile, large: true) is { } icon)
            children.Add(new Image { Source = icon, Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Left });
        children.Add(new TextBlock { Text = row.Label, TextWrapping = TextWrapping.Wrap });
        if (row.Entry is { } entry)
        {
            children.Add(new TextBlock { Text = ShellFileIcons.GetTypeName(entry.Name, entry.IsFolder) });
            if (entry.Size is { } size) children.Add(new TextBlock { Text = DesktopText.FormatSize(size) });
            var metadata = entry.Metadata;
            if (metadata.GetListingDate() is { } date)
                children.Add(new TextBlock { Text = $"{(metadata.Modified.HasValue ? "修改时间" : "创建时间")}：{PropertyDate(date)}", TextWrapping = TextWrapping.Wrap });
        }
        children.Add(RibbonButton("属性", Symbol.Document, () => ShowPropertiesAsync(row), compact: true));
    }

    private Task PreviewSelectionAsync() => FilesList.SelectedItems.Count == 1 && ActiveRow is { IsFile: true } row
        ? OpenRowAsync(row) : Task.CompletedTask;

    internal Task PreviewActivatedFileAsync(CloudFolder folder, SmartCloudCrumb[] trail, CloudEntry entry) =>
        CurrentFolder == folder ? PreviewFileAsync(folder, trail, entry) : Task.CompletedTask;

    private async Task PreviewFileAsync(CloudFolder folder, SmartCloudCrumb[] trail, CloudEntry entry,
        Func<CancellationToken, Task>? validateShortcut = null)
    {
        if (_closed || _connection is not { } connection || _navigation is not { } navigation || entry.IsFolder) return;
        if (await RunTaskAsync(connection, "Preview file", async (task, ct) =>
        {
            if (validateShortcut is not null) await validateShortcut(ct).ConfigureAwait(false);
            await OpenPreviewFileAsync(connection, folder, trail, entry, ct, TransferProgress(task, "下载", entry.Name, ct))
                .ConfigureAwait(false);
        }, navigation.Token, retry: () =>
        {
            if (navigation == _navigation && connection == _connection)
                _ = PreviewFileAsync(folder, trail, entry, validateShortcut);
        }, error: "无法打开此文件或在文件资源管理器中显示它。也可以使用下载命令保存文件。", subject: entry.Name))
        {
            if (validateShortcut is not null) Navigate(trail, refresh: false);
            NoteRecent(folder, trail, entry);
        }
    }

    internal static async Task OpenPreviewFileAsync(SmartCloudConnection connection, CloudFolder folder, SmartCloudCrumb[] trail,
        CloudEntry entry, CancellationToken ct, IProgress<(long Received, long? Total)>? progress)
    {
        // Listings have no age guarantee. Check the full entry in its original parent.
        var rows = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false);
        if (!rows.Contains(entry)) throw new FileNotFoundException();
        var path = await connection.Content.GetPreviewPathAsync(folder, entry, ct, progress).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        DesktopFileOpen.OpenOrReveal(path);
        LessonFiles.NoteOpened(connection, folder, trail, entry, path);
    }

    private CloudAccount? PastFilesAccount() => _connection is { } connection && CurrentFolder is { FolderId: 0 } folder &&
        connection.Drives(folder.AccountId).Any(drive => drive.DiskId == folder.DiskId && drive.IsPersonal)
        ? connection.Catalog.Accounts.FirstOrDefault(account => account.Id == folder.AccountId) : null;

    private void UpdatePastFilesVisibility() => PastFilesButton.Visibility = PastFilesAccount() is null ? Visibility.Collapsed : Visibility.Visible;

    private void PastFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || PastFilesAccount() is not { } account) return;
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            start.ArgumentList.Add(LessonFiles.PreviewDirectory(account));
            using var process = System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            _connection?.Record("Open previous files folder", ex);
            ShowNotice("无法打开以前打开过的文件目录。");
        }
    }
}
