using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SmartCloud.Client;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    internal IntPtr WindowHandle { get; set; }
    internal UIElement CaptionDragTarget => TitleDragArea;
    internal void UpdateCaption(string location, double inset)
    {
        QuickTitle.Text = $"{location} — SmartCloud";
        // The native title bar can report an unavailable inset during window or DPI changes.
        CaptionInset.Width = new GridLength(double.IsFinite(inset) && inset > 0 ? inset : 0);
    }
    private readonly List<(Button Button, Func<bool> Enabled)> _ribbonActions = [];
    private ToggleButton? _activeRibbonTab;
    private FrameworkElement? _activeRibbonPage;
    private Button? _openFolderInNewWindow;
    private Button? _undoRibbonButton;
    private readonly HashSet<(CloudFolder Folder, long Id, bool IsFolder)> _hiddenEntries = [];
    private bool _showHiddenEntries;

    private SmartCloudRow? ActiveRow => CurrentFolder is null
        ? AccountsList.SelectedItem as SmartCloudRow ?? SharedList.SelectedItem as SmartCloudRow
        : FilesList.SelectedItems.Count == 1 ? FilesList.SelectedItem as SmartCloudRow : null;

    private bool HasFileSelection => FilesList.SelectedItems.Count > 0 && FilesList.SelectedItems.OfType<SmartCloudRow>().All(row => row.IsFile);
    private bool HasSelection => CurrentFolder.HasValue && FilesList.SelectedItems.Count != 0;
    private bool InFolder => CurrentFolder.HasValue;

    private void InitializeRibbon()
    {
        var file = new Button { Content = "文件", Padding = new Thickness(12, 4, 12, 4) };
        var menu = new MenuFlyout();
        AddRibbonMenuItem(menu, "新建窗口", Symbol.NewWindow, () => { NewWindow(); return Task.CompletedTask; });
        AddRibbonMenuItem(menu, "设置", Symbol.Setting, () => { Settings_Click(this, new RoutedEventArgs()); return Task.CompletedTask; });
        AddRibbonMenuItem(menu, "退出 SmartCloud", Symbol.Cancel, () => { DesktopApp.Instance.Quit(); return Task.CompletedTask; });
        file.Click += (_, _) => ShowRibbonPage(null, null);
        file.Flyout = menu;
        RibbonTabs.Children.Add(file);
        var home = AddRibbonPage("主页");
        var view = AddRibbonPage("查看");
        AddRibbonTab("SmartCloud 客户端", CloudRibbon);
        AddHandler(PointerPressedEvent, new PointerEventHandler(Ribbon_OutsidePointerPressed), handledEventsToo: true);
        PreviewKeyDown += Ribbon_PreviewKeyDown;

        AddGroup(home, "剪贴板",
            RibbonButton("固定到快速访问", Symbol.Pin, PinCurrentAsync, () => ActiveRow is not null || InFolder),
            RibbonButton("复制", Symbol.Copy, () => CopyAsync(SelectedEntries(), cut: false), () => HasFileSelection),
            RibbonButton("粘贴", Symbol.Paste, PasteAsync, () => InFolder),
            RibbonColumn(RibbonButton("剪切", Symbol.Cut, () => CopyAsync(SelectedEntries(), cut: true), () => HasSelection, compact: true),
                RibbonButton("复制路径", Symbol.Link, () => CopyCloudPathAsync(ActiveRow), () => ActiveRow?.Folder is not null || InFolder, compact: true),
                RibbonButton("粘贴快捷方式", Symbol.Add, PasteShortcutAsync, () => InFolder, compact: true)));
        AddGroup(home, "组织", RibbonColumn(
            RibbonButton("移动到…", Symbol.MoveToFolder, () => TransferToAsync(copy: false), () => HasSelection, compact: true),
            RibbonButton("复制到…", Symbol.Copy, () => TransferToAsync(copy: true), () => HasFileSelection, compact: true)),
            RibbonColumn(RibbonButton("删除", Symbol.Delete, () => DeleteAsync(SelectedEntries()), () => HasSelection, compact: true),
                RibbonButton("重命名", Symbol.Edit, RenameSelectionAsync, () => ActiveRow?.Entry is not null, compact: true)));
        AddGroup(home, "新建", RibbonButton("新建文件夹", Symbol.NewFolder, CreateFolderAsync, () => InFolder),
            RibbonButton("上传文件", Symbol.Upload, UploadPickedFilesAsync, () => InFolder));
        _openFolderInNewWindow = RibbonButton("在新窗口中打开", Symbol.NewWindow,
            () => ActiveRow is { IsFolder: true } row ? OpenRowInNewWindowAsync(row) : Task.CompletedTask, compact: true);
        _undoRibbonButton = RibbonButton("撤销", Symbol.Undo, UndoOperationAsync, compact: true);
        AddGroup(home, "打开", RibbonButton("属性", Symbol.Document, () => ShowPropertiesAsync(ActiveRow), () => ActiveRow is not null || InFolder),
            RibbonColumn(RibbonButton("打开", Symbol.OpenFile, OpenSelectionAsync, () => ActiveRow is { IsFile: false }, compact: true),
                _openFolderInNewWindow, _undoRibbonButton),
            RibbonColumn(RibbonButton("预览", Symbol.Preview, PreviewSelectionAsync, () => ActiveRow?.IsFile == true, compact: true),
                RibbonButton("下载…", Symbol.Download, DownloadPickedFilesAsync, () => HasFileSelection, compact: true)));
        AddGroup(home, "选择", RibbonColumn(
            RibbonButton("全部选择", Symbol.SelectAll, () => ChangeFileSelection(1), () => InFolder, compact: true),
            RibbonButton("全部取消", Symbol.ClearSelection, () => ChangeFileSelection(0), () => HasSelection, compact: true),
            RibbonButton("反向选择", Symbol.Bullets, () => ChangeFileSelection(-1), () => InFolder, compact: true)));

        AddGroup(view, "窗格", RibbonButton("导航窗格", Symbol.View, ToggleNavigationPaneAsync),
            RibbonButton("详细信息窗格", Symbol.List, ToggleDetailsPaneAsync, () => InFolder));
        string[] layoutNames = ["超大图标", "大图标", "中等图标", "小图标", "列表", "详细信息", "平铺", "内容"];
        var modes = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < layoutNames.Length; i++)
        {
            if (i < 3) modes.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (i < 3) modes.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int mode = i;
            var button = RibbonButton(layoutNames[i], i == 5 ? Symbol.List : Symbol.View, () => SetLayoutAsync(mode), () => InFolder, compact: true);
            Grid.SetColumn(button, i % 3);
            Grid.SetRow(button, i / 3);
            modes.Children.Add(button);
        }
        AddGroup(view, "布局", modes);
        AddGroup(view, "当前视图", MenuButton("排序方式", Symbol.Sort, SortMenu), MenuButton("分组依据", Symbol.List, GroupMenu),
            RibbonButton("选项", Symbol.Setting, ShowViewOptionsAsync, () => InFolder));
        AddGroup(view, "显示 / 隐藏", RibbonColumn(
            RibbonCheck("项目复选框", true, enabled => { FilesList.IsMultiSelectCheckBoxEnabled = enabled; UpdateRibbonSelection(); RenderFolder(force: true); }),
            RibbonCheck("文件扩展名", true, _ => ToggleFileExtensions()),
            RibbonCheck("隐藏的项目", false, enabled => { _showHiddenEntries = enabled; RenderFolder(force: true); })),
            RibbonButton("隐藏 / 恢复所选项目", Symbol.HideBcc, ToggleHiddenSelectionAsync, () => HasSelection));

        InitializeQuickToolbar();
        AddStatusLayoutButton("详细信息", "\uE8FD", 5);
        AddStatusLayoutButton("大图标", "\uE80A", 1);
        UpdateRibbonSelection();
    }

    private void AddStatusLayoutButton(string title, string glyph, int layout)
    {
        var icon = new FontIcon { Style = (Style)Resources["StatusBarIcon"], Glyph = glyph };
        var button = new Button { Style = (Style)Resources["StatusBarButton"], Content = icon };
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, title);
        button.Click += (_, _) => SetLayout(layout);
        StatusLayoutButtons.Children.Add(button);
    }

    private StackPanel AddRibbonPage(string title)
    {
        var page = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
        RibbonGroups.Children.Add(page);
        AddRibbonTab(title, page);
        return page;
    }

    private void AddRibbonTab(string title, FrameworkElement page)
    {
        var tab = new ToggleButton { Content = title, Padding = new Thickness(10, 4, 10, 4), BorderThickness = new Thickness(0), Background = SidebarTransparent };
        tab.Click += (_, _) =>
        {
            if (ReferenceEquals(_activeRibbonTab, tab)) ShowRibbonPage(null, null);
            else ShowRibbonPage(tab, page);
        };
        RibbonTabs.Children.Add(tab);
    }

    private void ShowRibbonPage(ToggleButton? tab, FrameworkElement? page)
    {
        if (_activeRibbonTab is not null) _activeRibbonTab.IsChecked = false;
        if (_activeRibbonPage is not null) _activeRibbonPage.Visibility = Visibility.Collapsed;
        _activeRibbonTab = tab;
        _activeRibbonPage = page;
        if (tab is not null) tab.IsChecked = true;
        if (page is not null) page.Visibility = Visibility.Visible;
        if (page is not null) UpdateContextualRibbonCommands();
        bool groups = page is not null && !ReferenceEquals(page, CloudRibbon);
        RibbonScroll.Visibility = groups ? Visibility.Visible : Visibility.Collapsed;
        RibbonBand.Visibility = page is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Ribbon_OutsidePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_activeRibbonTab is null) return;
        for (var target = e.OriginalSource as DependencyObject; target is not null; target = VisualTreeHelper.GetParent(target))
            if (ReferenceEquals(target, RibbonBand) || ReferenceEquals(target, RibbonTabs)) return;
        ShowRibbonPage(null, null);
    }

    private void Ribbon_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialog is not null || _activeRibbonTab is not { } tab || e.Key != Windows.System.VirtualKey.Escape) return;
        ShowRibbonPage(null, null);
        tab.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    private void AddGroup(Panel host, string title, params UIElement[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in controls) row.Children.Add(control);
        var content = new Grid { Padding = new Thickness(6, 2, 6, 1) };
        content.RowDefinitions.Add(new RowDefinition());
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(row);
        var caption = new TextBlock { Text = title, FontSize = 11, Opacity = 0.72, HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetRow(caption, 1);
        content.Children.Add(caption);
        host.Children.Add(new Border { BorderThickness = new Thickness(0, 0, 1, 0), BorderBrush = Resources.TryGetValue("DividerStrokeColorDefaultBrush", out var brush) ? brush as Brush : null, Child = content });
    }

    private static StackPanel RibbonColumn(params UIElement[] controls)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var control in controls) stack.Children.Add(control);
        return stack;
    }

    private Button RibbonButton(string title, Symbol icon, Func<Task> action, Func<bool>? enabled = null, bool compact = false)
    {
        var stack = new StackPanel { Orientation = compact ? Orientation.Horizontal : Orientation.Vertical, Spacing = 3 };
        stack.Children.Add(new SymbolIcon { Symbol = icon, HorizontalAlignment = HorizontalAlignment.Center, MaxHeight = compact ? 16 : 24 });
        stack.Children.Add(new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var button = RibbonControl(title, stack, compact ? 25 : 52);
        button.Click += async (_, _) => { if (!_closed && (enabled?.Invoke() ?? true)) await action(); };
        if (enabled is not null) _ribbonActions.Add((button, enabled));
        return button;
    }

    private Button IconButton(string title, Symbol icon, Func<Task> action, Func<bool>? enabled = null)
    {
        var button = RibbonControl(title, new SymbolIcon { Symbol = icon }, 30);
        button.Width = 32;
        button.Click += async (_, _) => { if (!_closed && (enabled?.Invoke() ?? true)) await action(); };
        if (enabled is not null) _ribbonActions.Add((button, enabled));
        return button;
    }

    private static Button RibbonControl(string title, UIElement content, double height)
    {
        var button = new Button { Content = content, MinHeight = height, Padding = new Thickness(5, 1, 5, 1), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, title);
        return button;
    }

    private Button MenuButton(string title, Symbol icon, Func<MenuFlyoutSubItem> items)
    {
        var button = RibbonButton(title, icon, () => Task.CompletedTask, () => InFolder);
        button.Click += (_, _) =>
        {
            var submenu = items();
            var flyout = new MenuFlyout();
            while (submenu.Items.Count > 0)
            {
                var item = submenu.Items[0];
                submenu.Items.RemoveAt(0);
                flyout.Items.Add(item);
            }
            flyout.ShowAt(button);
        };
        return button;
    }

    private static CheckBox RibbonCheck(string title, bool value, Action<bool> changed)
    {
        var box = new CheckBox { Content = title, IsChecked = value, MinHeight = 24, Padding = new Thickness(3, 0, 0, 0), FontSize = 12 };
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    private void AddRibbonMenuItem(MenuFlyout menu, string title, Symbol icon, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = title, Icon = new SymbolIcon { Symbol = icon } };
        item.Click += async (_, _) => { if (!_closed) await action(); };
        menu.Items.Add(item);
    }

    private void UpdateRibbonSelection()
    {
        foreach (var (button, enabled) in _ribbonActions) button.IsEnabled = enabled();
        UpdateContextualRibbonCommands();
        SelectAllItems.Visibility = FilesList.IsMultiSelectCheckBoxEnabled ? Visibility.Visible : Visibility.Collapsed;
        SelectAllItems.IsEnabled = FilesList.Items.Count > 0;
        SelectAllItems.IsChecked = FilesList.Items.Count != 0 && FilesList.SelectedItems.Count == FilesList.Items.Count;
        UpdateInfoPane();
    }

    private void UpdateContextualRibbonCommands()
    {
        if (_openFolderInNewWindow is not null)
            _openFolderInNewWindow.Visibility = ActiveRow?.IsFolder == true ? Visibility.Visible : Visibility.Collapsed;
        if (_undoRibbonButton is { } undo)
        {
            string? label = UndoLabel;
            undo.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
            undo.IsEnabled = CanUndoOperation;
            if (label is not null && undo.Content is StackPanel stack && stack.Children[1] is TextBlock text)
            {
                text.Text = label;
                AutomationProperties.SetName(undo, label);
                ToolTipService.SetToolTip(undo, label + " (Ctrl+Z)");
            }
        }
        UpdateQuickToolbar();
    }

    private Task ChangeFileSelection(int mode)
    {
        if (!InFolder) return Task.CompletedTask;
        if (mode > 0) FilesList.SelectAll();
        else if (mode == 0) FilesList.SelectedItems.Clear();
        else
        {
            var before = FilesList.SelectedItems.OfType<SmartCloudRow>().ToHashSet();
            FilesList.SelectedItems.Clear();
            foreach (var row in VisibleFileRows)
                if (!before.Contains(row)) FilesList.SelectedItems.Add(row);
        }
        return Task.CompletedTask;
    }

    private void SelectAllItems_Click(object sender, RoutedEventArgs e) => _ = ChangeFileSelection(SelectAllItems.IsChecked == true ? 1 : 0);
    private void SortColumn_Click(object sender, RoutedEventArgs e) { if (sender is Button { Tag: string key }) ToggleFolderSort(key); }
    private void SelectAll_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (CanUseTransferShortcut()) { e.Handled = true; _ = ChangeFileSelection(1); } }
    private async void Rename_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (CanUseTransferShortcut() && ActiveRow?.Entry is not null) { e.Handled = true; await RenameSelectionAsync(); } }
    private async void Undo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!CanUseHistoryShortcut() || !CanUndoOperation) return;
        e.Handled = true;
        await UndoOperationAsync();
    }

    private async void Redo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!CanUseHistoryShortcut() || !CanRedoOperation) return;
        e.Handled = true;
        await RedoOperationAsync();
    }

    private bool CanUseHistoryShortcut() => _dialog is null && XamlRoot is { } root &&
        FocusManager.GetFocusedElement(root) is not TextBox;
    private async void Properties_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { if (_dialog is null && (ActiveRow is not null || InFolder)) { e.Handled = true; await ShowPropertiesAsync(ActiveRow); } }

    private Task RenameSelectionAsync() => ActiveRow?.Entry is { } entry ? RenameEntryAsync(entry) : Task.CompletedTask;
    private Task OpenSelectionAsync() => ActiveRow is { } row ? OpenRowAsync(row) : Task.CompletedTask;
    private Task SetLayoutAsync(int index) { SetLayout(index); return Task.CompletedTask; }
    private Task ToggleNavigationPaneAsync() { NavigationPaneColumn.Width = new GridLength(NavigationPaneColumn.Width.Value > 0 ? 0 : 204); return Task.CompletedTask; }
    private bool VisibleEntry(CloudFolder folder, CloudEntry entry) => _showHiddenEntries || !_hiddenEntries.Contains((folder, entry.Id, entry.IsFolder));

    private Task ToggleHiddenSelectionAsync()
    {
        if (CurrentFolder is { } folder)
        {
            var keys = SelectedEntries().Select(entry => (folder, entry.Id, entry.IsFolder)).ToArray();
            if (keys.All(_hiddenEntries.Contains)) _hiddenEntries.ExceptWith(keys);
            else _hiddenEntries.UnionWith(keys);
            RenderFolder(force: true);
        }
        return Task.CompletedTask;
    }
}
