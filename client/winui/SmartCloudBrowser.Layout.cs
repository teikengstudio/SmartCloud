// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using SmartCloud.Client;

namespace SmartCloud.Desktop
{
    public sealed partial class SmartCloudBrowser
    {
        private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private const int DetailsLayout = 5;
        private const string FolderType = "文件夹";
        private const string UnknownGroup = "未知";
        private static readonly string[] LayoutNames = ["超大图标", "大图标", "中等图标", "小图标", "列表", "详细信息", "平铺", "内容"];
        private static readonly (string Key, string Label)[] FolderColumns = [("name", "名称"), ("date", "日期"), ("type", "类型"), ("size", "大小")];
        private static readonly string[] SizeGroups = [FolderType, "空 (0 字节)", "极小 (≤16 KB)", "小 (≤1 MB)", "中等 (≤128 MB)", "大 (≤1 GB)", "很大 (≤4 GB)", "巨大 (>4 GB)", UnknownGroup];

        private int _folderLayout = DetailsLayout;
        private string _sortKey = "name";
        private bool _sortDescending;
        private string _groupKey = "none";
        private bool _showExtensions = true;
        private SmartCloudRow[] _visibleFileRows = [];
        private ItemsPanelTemplate? _listItemsPanel;
        private CollectionViewSource? _folderGroups;
        private SolidColorBrush? _transparentFileRow;
        private IReadOnlyList<SmartCloudRow> VisibleFileRows => FilesList.ItemsSource is null ? [] : _visibleFileRows;

        private IEnumerable<CloudEntry> OrderFolderEntries(IEnumerable<CloudEntry> entries)
        {
            var foldersFirst = entries.OrderByDescending(entry => entry.IsFolder);
            var text = StringComparer.CurrentCultureIgnoreCase;
            IOrderedEnumerable<CloudEntry> Sort<TKey>(Func<CloudEntry, TKey> key, IComparer<TKey>? comparer = null) => _sortDescending
                ? foldersFirst.ThenByDescending(key, comparer)
                : foldersFirst.ThenBy(key, comparer);

            return _sortKey switch
            {
                "date" => Sort(entry => entry.Metadata.GetListingSortDate()).ThenBy(entry => entry.Name, text),
                "type" => Sort(FileType, text).ThenBy(entry => entry.Name, text),
                "size" => Sort(entry => entry.Size).ThenBy(entry => entry.Name, text),
                _ => Sort(entry => entry.Name, text),
            };
        }

        private static string FileType(CloudEntry entry) => entry.IsFolder ? FolderType
            : Path.GetExtension(entry.Name) is { Length: > 1 } extension ? $"{extension[1..].ToUpperInvariant()} 文件" : "文件";

        private static string NameGroup(string name) => name.Length == 0 ? "其他" : char.ToUpperInvariant(name[0]) switch
        {
            >= 'A' and <= 'H' => "A–H",
            >= 'I' and <= 'P' => "I–P",
            >= 'Q' and <= 'Z' => "Q–Z",
            var first when char.IsDigit(first) => "0–9",
            var first when char.IsLetter(first) => StringInfo.GetNextTextElement(name).ToUpperInvariant(),
            _ => "其他",
        };

        private static string SizeGroup(CloudEntry? entry) => SizeGroups[entry is { IsFolder: true } ? 0 : entry?.Size switch
        {
            null or < 0 => 8,
            0 => 1,
            <= 16 * 1024 => 2,
            <= 1024 * 1024 => 3,
            <= 128 * 1024 * 1024 => 4,
            <= 1024L * 1024 * 1024 => 5,
            <= 4L * 1024 * 1024 * 1024 => 6,
            _ => 7,
        }];

        private IGrouping<string, SmartCloudRow>[] GroupFolderRows(SmartCloudRow[] rows)
        {
            var groups = rows.GroupBy(row => _groupKey switch
            {
                "date" => row.Entry?.Metadata.GetListingDate()?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? UnknownGroup,
                "type" => row.Entry is { } entry ? FileType(entry) : UnknownGroup,
                "size" => SizeGroup(row.Entry),
                _ => NameGroup(row.Label),
            }, StringComparer.OrdinalIgnoreCase);

            return (_groupKey switch
            {
                "date" => groups.OrderBy(group => group.Key == UnknownGroup).ThenByDescending(group => group.Key, StringComparer.Ordinal),
                "type" => groups.OrderBy(group => group.Key != FolderType).ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase),
                "size" => groups.OrderBy(group => Array.IndexOf(SizeGroups, group.Key)),
                _ => groups.OrderBy(group => group.Key == "其他").ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase),
            }).ToArray();
        }

        private void ApplyFolderLayout(SmartCloudRow[] rows, HashSet<CloudEntry?> selected)
        {
            // The light template lets the virtualizing panels recycle each realized row's controls.
            FilesList.ItemTemplate ??= (DataTemplate)XamlReader.Load($"<DataTemplate xmlns='{XamlNamespace}'><Border /></DataTemplate>");
            bool columns = _folderLayout == 4;
            var panel = _folderLayout switch
            {
                DetailsLayout or 7 => (ItemsPanelTemplate)Resources["DetailItemsPanel"],
                4 => _listItemsPanel ??= (ItemsPanelTemplate)XamlReader.Load($"<ItemsPanelTemplate xmlns='{XamlNamespace}'><ItemsWrapGrid Orientation='Vertical' GroupHeaderPlacement='Top' /></ItemsPanelTemplate>"),
                _ => (ItemsPanelTemplate)Resources["TileItemsPanel"],
            };
            if (!ReferenceEquals(FilesList.ItemsPanel, panel))
            {
                FilesList.ItemsSource = null;
                ScrollViewer.SetHorizontalScrollMode(FilesList, columns ? ScrollMode.Enabled : ScrollMode.Disabled);
                ScrollViewer.SetHorizontalScrollBarVisibility(FilesList, columns ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
                ScrollViewer.SetVerticalScrollMode(FilesList, columns ? ScrollMode.Disabled : ScrollMode.Enabled);
                ScrollViewer.SetVerticalScrollBarVisibility(FilesList, columns ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
                FilesList.ItemsPanel = panel;
            }
            UpdateFolderHeaders();

            _visibleFileRows = rows;
            if (_groupKey == "none" || rows.Length == 0)
            {
                FilesList.ItemsSource = rows;
                _folderGroups = null;
            }
            else
            {
                if (FilesList.GroupStyle.Count == 0)
                    FilesList.GroupStyle.Add(new GroupStyle
                    {
                        HeaderTemplate = (DataTemplate)XamlReader.Load($$"""
                            <DataTemplate xmlns='{{XamlNamespace}}'>
                                <TextBlock Text='{Binding Key}' AutomationProperties.HeadingLevel='Level2' Margin='10,10,10,4'
                                           Foreground='{ThemeResource AccentTextFillColorPrimaryBrush}' FontWeight='SemiBold' />
                            </DataTemplate>
                            """),
                    });
                _folderGroups = new CollectionViewSource { IsSourceGrouped = true, Source = GroupFolderRows(rows) };
                FilesList.ItemsSource = _folderGroups.View;
            }
            if (selected.Count == 0)
                return;
            if (selected.Count == rows.Length && rows.All(row => selected.Contains(row.Entry)))
            {
                FilesList.SelectAll();
                return;
            }
            foreach (var row in rows)
                if (selected.Contains(row.Entry))
                    FilesList.SelectedItems.Add(row);
        }

        private void UpdateFolderHeaders()
        {
            HeaderRow.Visibility = _folderLayout == DetailsLayout ? Visibility.Visible : Visibility.Collapsed;
            SelectAllItems.Visibility = FilesList.IsMultiSelectCheckBoxEnabled ? Visibility.Visible : Visibility.Collapsed;
            SetColumn(NameColumn, FolderColumns[0]);
            SetColumn(DateColumn, FolderColumns[1]);
            SetColumn(TypeColumn, FolderColumns[2]);
            SetColumn(SizeColumn, FolderColumns[3]);

            void SetColumn(Button button, (string Key, string Label) column)
            {
                bool sorted = _sortKey == column.Key;
                button.Content = sorted ? column.Label + (_sortDescending ? "  ↓" : "  ↑") : column.Label;
                AutomationProperties.SetName(button, sorted ? column.Label + (_sortDescending ? "，降序" : "，升序") : column.Label);
            }
        }

        private void SetLayout(int index)
        {
            if ((uint)index >= (uint)LayoutNames.Length || _folderLayout == index)
                return;
            _folderLayout = index;
            RenderFolder(force: true);
        }

        private void ToggleFileExtensions()
        {
            _showExtensions = !_showExtensions;
            RenderFolder(force: true);
        }

        private void ToggleFolderSort(string key) => SetFolderSort(key, _sortKey == key && !_sortDescending);

        private void SetFolderSort(string key, bool descending)
        {
            if (_sortKey == key && _sortDescending == descending)
                return;
            (_sortKey, _sortDescending) = (key, descending);
            RenderFolder(force: true);
        }

        private void SetFolderGroup(string key)
        {
            if (_groupKey == key)
                return;
            _groupKey = key;
            RenderFolder(force: true);
        }

        private MenuFlyoutSubItem ViewMenu()
        {
            var menu = new MenuFlyoutSubItem { Text = "查看" };
            for (int i = 0; i < LayoutNames.Length; ++i)
            {
                int index = i;
                AddRadioItem(menu, "layout", LayoutNames[i], _folderLayout == i, () => SetLayout(index));
            }
            return menu;
        }

        private MenuFlyoutSubItem SortMenu()
        {
            var menu = new MenuFlyoutSubItem { Text = "排序方式" };
            foreach (var (key, label) in FolderColumns)
                AddRadioItem(menu, "sort", label, _sortKey == key, () => SetFolderSort(key, _sortDescending));
            menu.Items.Add(new MenuFlyoutSeparator());
            AddRadioItem(menu, "direction", "升序", !_sortDescending, () => SetFolderSort(_sortKey, false));
            AddRadioItem(menu, "direction", "降序", _sortDescending, () => SetFolderSort(_sortKey, true));
            return menu;
        }

        private MenuFlyoutSubItem GroupMenu()
        {
            var menu = new MenuFlyoutSubItem { Text = "分组依据" };
            AddRadioItem(menu, "group", "无", _groupKey == "none", () => SetFolderGroup("none"));
            foreach (var (key, label) in FolderColumns)
                AddRadioItem(menu, "group", label, _groupKey == key, () => SetFolderGroup(key));
            return menu;
        }

        private static void AddRadioItem(MenuFlyoutSubItem menu, string group, string label, bool selected, Action action)
        {
            var item = new RadioMenuFlyoutItem { GroupName = group, Text = label, IsChecked = selected };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        private async Task ShowViewOptionsAsync()
        {
            var form = new StackPanel { Spacing = 8 };
            var layout = AddPicker("查看", LayoutNames, _folderLayout);
            var labels = FolderColumns.Select(column => column.Label).ToArray();
            var sort = AddPicker("排序方式", labels, Array.FindIndex(FolderColumns, column => column.Key == _sortKey));
            var direction = AddPicker("排序顺序", ["升序", "降序"], _sortDescending ? 1 : 0);
            var group = AddPicker("分组依据", ["无", .. labels], 1 + Array.FindIndex(FolderColumns, column => column.Key == _groupKey));
            var folder = CurrentFolder;
            if (await ShowDialogAsync("自定义文件夹视图", form, "Save") != ContentDialogResult.Primary || _closed || CurrentFolder != folder)
                return;
            _folderLayout = layout.SelectedIndex;
            _sortKey = FolderColumns[sort.SelectedIndex].Key;
            _sortDescending = direction.SelectedIndex == 1;
            _groupKey = group.SelectedIndex == 0 ? "none" : FolderColumns[group.SelectedIndex - 1].Key;
            RenderFolder(force: true);

            ComboBox AddPicker(string label, string[] choices, int selected)
            {
                var picker = new ComboBox { Header = label, ItemsSource = choices, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
                form.Children.Add(picker);
                return picker;
            }
        }

        private sealed class FileRowVisual(int layout, Grid root, Image image, FontIcon fallback, TextBlock name, TextBlock? type, TextBlock? date, TextBlock? size)
        {
            public int Layout { get; } = layout;
            public Grid Root { get; } = root;
            public Image Image { get; } = image;
            public FontIcon Fallback { get; } = fallback;
            public TextBlock Name { get; } = name;
            public TextBlock? Type { get; } = type;
            public TextBlock? Date { get; } = date;
            public TextBlock? Size { get; } = size;
        }

        private void DriveTiles_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double width = Math.Floor(e.NewSize.Width);
            if (width < 1 || width == Math.Floor(e.PreviousSize.Width))
                return;
            // Use the viewport, not the window width: sidebar and details both affect the tile grid.
            double columns = Math.Max(1, Math.Floor(width / 228));
            ((ItemsWrapGrid)sender).ItemWidth = Math.Min(280, Math.Floor(width / columns));
        }

        private void FileItem_ContentChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
        {
            if (e.ItemContainer.ContentTemplateRoot is not Border host)
                return;
            if (e.InRecycleQueue)
            {
                if (host.Child is Grid oldRow)
                {
                    oldRow.DataContext = null;
                    oldRow.CanDrag = oldRow.AllowDrop = false;
                }
                return;
            }
            if (e.Item is not SmartCloudRow { Entry: { } entry } row)
                return;
            if (host.Tag is not FileRowVisual visual || visual.Layout != _folderLayout)
            {
                visual = CreateFileRowVisual(_folderLayout);
                host.Tag = visual;
                host.Child = visual.Root;
            }
            e.ItemContainer.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            e.ItemContainer.VerticalContentAlignment = VerticalAlignment.Stretch;
            e.ItemContainer.MinHeight = 0;
            e.ItemContainer.MinWidth = 0;
            e.ItemContainer.Padding = new Thickness(0);
            e.ItemContainer.Margin = _folderLayout is DetailsLayout or 7 ? new Thickness(0) : new Thickness(2);

            string name = row.Label;
            if (!_showExtensions && row.IsFile && Path.GetExtension(name) is { Length: > 0 } extension && extension.Length < name.Length)
                name = name[..^extension.Length];
            visual.Root.DataContext = row;
            visual.Root.AllowDrop = row.IsFolder;
            visual.Root.CanDrag = row.IsFile;
            AutomationProperties.SetName(e.ItemContainer, row.Label);
            visual.Name.Text = name;
            ToolTipService.SetToolTip(visual.Root, row.Label);

            var icon = ShellFileIcons.GetImage(entry.Name, entry.IsFolder, large: visual.Image.Width >= 32);
            visual.Image.Source = icon;
            visual.Image.Visibility = icon is null ? Visibility.Collapsed : Visibility.Visible;
            visual.Fallback.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
            visual.Fallback.Glyph = row.Glyph;
            if (visual.Type is { } type)
                type.Text = FileType(entry);
            if (visual.Date is { } date)
                date.Text = entry.Metadata.GetListingDate()?.ToString("yyyy-MM-dd HH:mm:ssK", CultureInfo.InvariantCulture) ?? string.Empty;
            if (visual.Size is { } size)
                size.Text = row.Size;
        }

        private FileRowVisual CreateFileRowVisual(int layout)
        {
            var (width, height, iconSize) = layout switch
            {
                0 => (180d, 164d, 112d),
                1 => (116d, 112d, 64d),
                2 => (88d, 88d, 40d),
                3 => (142d, 28d, 16d),
                4 => (198d, 28d, 16d),
                DetailsLayout => (double.NaN, 28d, 16d),
                6 => (246d, 66d, 40d),
                _ => (double.NaN, 60d, 32d),
            };
            var root = new Grid
            {
                Width = width,
                Height = height,
                ColumnSpacing = 10,
                Padding = new Thickness(10, 2, 10, 2),
                Background = _transparentFileRow ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            root.ContextRequested += FileRow_ContextRequested;
            root.DoubleTapped += Row_DoubleTapped;
            root.DragOver += Folder_DragOver;
            root.DragStarting += FileRow_DragStarting;
            root.Drop += Folder_Drop;

            var name = FileText();
            var icon = new Grid { Width = iconSize, Height = iconSize, VerticalAlignment = VerticalAlignment.Center };
            var image = new Image { Width = iconSize, Height = iconSize };
            var fallback = new FontIcon { FontSize = iconSize };
            icon.Children.Add(fallback);
            icon.Children.Add(image);
            TextBlock? type = null, date = null, size = null;

            if (layout <= 2)
            {
                name.TextAlignment = TextAlignment.Center;
                name.TextWrapping = TextWrapping.Wrap;
                name.MaxLines = 2;
                var stack = new StackPanel { Spacing = 4, Padding = new Thickness(0, 4, 0, 0) };
                stack.Children.Add(icon);
                stack.Children.Add(name);
                root.Children.Add(stack);
            }
            else
            {
                root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                root.Children.Add(icon);
                if (layout is 6 or 7)
                {
                    var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    labels.Children.Add(name);
                    labels.Children.Add(type = FileText(12));
                    if (layout == 7)
                        labels.Children.Add(date = FileText(12));
                    AddFileCell(root, labels, 1);
                    root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    AddFileCell(root, size = FileText(12), 2);
                }
                else
                {
                    AddFileCell(root, name, 1);
                    if (layout == DetailsLayout)
                    {
                        root.ColumnDefinitions.Add(FileColumn(DateColumnWidth));
                        root.ColumnDefinitions.Add(FileColumn(TypeColumnWidth));
                        root.ColumnDefinitions.Add(FileColumn(SizeColumnWidth));
                        AddFileCell(root, date = FileText(), 2);
                        AddFileCell(root, type = FileText(), 3);
                        AddFileCell(root, size = FileText(), 4);
                    }
                }
            }
            return new(layout, root, image, fallback, name, type, date, size);
        }

        private static ColumnDefinition FileColumn(ColumnDefinition header)
        {
            var column = new ColumnDefinition();
            BindingOperations.SetBinding(column, ColumnDefinition.WidthProperty,
                new Binding { Source = header, Path = new PropertyPath(nameof(ColumnDefinition.Width)) });
            return column;
        }

        private static TextBlock FileText(double fontSize = 14) => new()
        {
            FontSize = fontSize,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private static void AddFileCell(Grid grid, FrameworkElement content, int column)
        {
            Grid.SetColumn(content, column);
            grid.Children.Add(content);
        }
    }
}
