using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartCloud.Client;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private async Task ShowPropertiesAsync(SmartCloudRow? row)
    {
        if (_closed || _dialog is not null || XamlRoot is not { } root || _navigation is not { } navigation)
            return;

        var connection = _connection;
        var folder = CurrentFolder;
        var entry = row?.Entry;
        if (row is null && folder is { FolderId: > 0 } current && _trail.Length > 1 && _trail[^2].Folder is { } parent)
            entry = connection?.Content.Cached(parent)?.FirstOrDefault(item => item.IsFolder && item.Id == current.FolderId);

        // Personal-drive breadcrumbs can contain the login name. Use the drive label, not the account label.
        string DriveLabel(CloudFolder address) => connection?.Drives(address.AccountId)
            .FirstOrDefault(drive => drive.DiskId == address.DiskId) switch
        {
            { IsPersonal: true } => L("SmartCloudPersonalDrive"),
            { } shared => shared.Name,
            _ => "云盘",
        };

        var trail = _trail.Select((crumb, index) => index == 1 && crumb.Folder is { } disk
            ? DriveLabel(disk) : crumb.Label).ToArray();
        var targetDrive = row?.Folder ?? (row is null && folder is { FolderId: 0 } ? folder : null);
        bool account = row is { Entry: null, AccountId: not null, Folder: null };
        bool file = entry is { IsFolder: false };
        string name = targetDrive is { } drive ? DriveLabel(drive)
            : account ? L("SmartCloudAccount") : row?.Label ?? trail[^1];
        string location = string.Join(" › ", trail, 0, row is null && trail.Length > 1 ? trail.Length - 1 : trail.Length);
        string extension = file ? Path.GetExtension(entry!.Name) : string.Empty;
        bool isFolder = !file && targetDrive is null && folder is not null;
        string type = file ? ShellFileIcons.GetTypeName(entry!.Name, folder: false)
            : targetDrive is not null ? "云盘" : account ? L("SmartCloudAccount")
            : isFolder ? "文件夹" : "位置";
        var usage = targetDrive is { } target ? connection?.StorageUsage(target.AccountId, target.DiskId) : null;

        var general = new StackPanel { Padding = new Thickness(12), Spacing = 10 };
        var details = new StackPanel { Padding = new Thickness(12), Spacing = 6 };
        var dividerBrush = Application.Current.Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var value)
            ? value as Brush : null;
        Border Divider() => new() { Height = 1, Background = dividerBrush, Margin = new Thickness(0, 4, 0, 4) };

        var image = file || isFolder ? ShellFileIcons.GetImage(name, isFolder, large: true) : null;
        UIElement icon = image is not null
            ? new Image { Source = image, Width = 36, Height = 36 }
            : new FontIcon
            {
                Glyph = file ? FileGlyph : isFolder ? FolderGlyph : account ? AccountGlyph : targetDrive is not null ? DriveGlyph : ThisPcGlyph,
                FontSize = 30,
            };
        var heading = new Grid { ColumnSpacing = 14 };
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var nameBox = new TextBox { Text = name, IsReadOnly = true };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(nameBox, "名称");
        Grid.SetColumn(nameBox, 1);
        heading.Children.Add(icon);
        heading.Children.Add(nameBox);

        general.Children.Add(heading);
        general.Children.Add(Divider());
        general.Children.Add(PropertyLine("类型：", type));
        general.Children.Add(Divider());
        general.Children.Add(PropertyLine("位置：", location));
        details.Children.Add(PropertyLine("属性", "值", header: true));
        details.Children.Add(Divider());
        details.Children.Add(PropertyLine("名称", name));
        details.Children.Add(PropertyLine("类型", type));
        if (extension.Length != 0)
            details.Children.Add(PropertyLine("扩展名", extension));
        details.Children.Add(PropertyLine("位置", location));
        if (targetDrive is not null || entry is not null || row is null && folder is not null)
        {
            string path = CanonicalPath(row) ?? "不可用";
            general.Children.Add(PropertyLine("路径：", path));
            details.Children.Add(PropertyLine("路径", path));
        }
        int generalRows = general.Children.Count;
        int detailRows = details.Children.Count;

        void Populate(CloudEntryMetadata metadata)
        {
            while (general.Children.Count > generalRows)
                general.Children.RemoveAt(general.Children.Count - 1);
            while (details.Children.Count > detailRows)
                details.Children.RemoveAt(details.Children.Count - 1);

            void Add(string label, string text)
            {
                general.Children.Add(PropertyLine(label + "：", text));
                details.Children.Add(PropertyLine(label, text));
            }

            if (metadata.Size is >= 0 and long size)
                Add("大小", PropertySize(size));
            if (usage is { } quota)
            {
                Add("云盘容量", quota.TotalBytes is long total ? PropertySize(total) : "未知");
                Add("云盘已用", quota.UsedBytes is long used ? PropertySize(used) : "未知");
            }
            if (metadata.Created is not null || metadata.Modified is not null)
                general.Children.Add(Divider());
            if (metadata.Created is { } created)
                Add("创建时间", PropertyDate(created));
            if (metadata.Modified is { } modified)
                Add("修改时间", PropertyDate(modified));
        }

        var listing = entry?.Metadata ?? default;
        Populate(listing);
        var tabs = new TabView
        {
            IsAddTabButtonVisible = false,
            TabWidthMode = TabViewWidthMode.SizeToContent,
            Width = Math.Clamp(root.Size.Width - 96, 208, 430),
            Height = Math.Clamp(root.Size.Height - 166, 150, 376),
        };
        tabs.TabItems.Add(new TabViewItem { Header = "常规", IsClosable = false, Content = new ScrollViewer { Content = general } });
        tabs.TabItems.Add(new TabViewItem
        {
            Header = "详细信息",
            IsClosable = false,
            Content = new Border
            {
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(1),
                Child = new ScrollViewer { Content = details },
            },
        });
        tabs.SelectedIndex = 0;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ActualTheme,
            Title = $"{name} 属性",
            Content = tabs,
            CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close,
        };
        var navigationToken = navigation.Token;
        using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(navigationToken);
        using var hideOnNavigation = navigationToken.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (_dialog == dialog)
                dialog.Hide();
        }));
        var read = Task.CompletedTask;
        _dialog = dialog;
        try
        {
            var result = dialog.ShowAsync();
            if (connection is not null && folder is { } address && entry is { IsFolder: false } selected &&
                connection.Content.Cached(address)?.Contains(selected) == true)
                read = ReadPropertiesAsync(connection, address, selected, readCancellation.Token);
            await result;
        }
        catch (Exception ex)
        {
            connection?.Record("Properties dialog", ex);
            if (!_closed && !navigationToken.IsCancellationRequested)
                ShowNotice("SmartCloudOperationFailed");
        }
        finally
        {
            _dialog = null;
            readCancellation.Cancel();
            await read;
        }

        async Task ReadPropertiesAsync(SmartCloudConnection active, CloudFolder address, CloudEntry selected, CancellationToken ct)
        {
            var task = AddTask("读取文件属性", selected.Name);
            try
            {
                CloudEntryMetadata metadata = default;
                await active.RunAsync(async token =>
                {
                    DispatcherQueue.TryEnqueue(() => task?.Update("进行中"));
                    metadata = await active.Content.GetFileMetadataAsync(address, selected, token).ConfigureAwait(false);
                }, ct);
                if (ct.IsCancellationRequested || _dialog != dialog || _connection != active ||
                    _navigation != navigation || active.Content.Cached(address)?.Contains(selected) != true)
                {
                    task?.Update("已取消", finished: true);
                    return;
                }
                if (metadata != listing)
                    Populate(metadata);
                task?.Update("已完成", finished: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                task?.Update("已取消", finished: true);
            }
            catch (Exception ex)
            {
                task?.Update("失败", finished: true);
                active.Record("Read file properties", ex);
            }
        }
    }

    private static Grid PropertyLine(string label, string value, bool header = false)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new(94) });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var key = new TextBlock { Text = label };
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = !header };
        if (header)
            key.FontWeight = text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        Grid.SetColumn(text, 1);
        grid.Children.Add(key);
        grid.Children.Add(text);
        return grid;
    }

    private static string PropertySize(long bytes)
    {
        string exact = bytes.ToString("N0", CultureInfo.GetCultureInfo("zh-CN"));
        return bytes < 1024 ? $"{exact} 字节" : $"{DesktopText.FormatSize(bytes)}（{exact} 字节）";
    }

    private static string PropertyDate(DateTime date) => date.ToString("yyyy年M月d日 HH:mm:ssK", CultureInfo.InvariantCulture);
}
