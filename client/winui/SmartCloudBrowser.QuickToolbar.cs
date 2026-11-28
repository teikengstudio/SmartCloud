using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SmartCloud.Desktop;

[Flags]
internal enum QuickToolbarCommand
{
    Undo = 1 << 0,
    Redo = 1 << 1,
    Delete = 1 << 2,
    Properties = 1 << 3,
    NewFolder = 1 << 4,
    Rename = 1 << 5,
    NewWindow = 1 << 6,
}

public sealed partial class SmartCloudBrowser
{
    private readonly List<(QuickToolbarCommand Command, Button Button, ToggleMenuFlyoutItem Toggle)> _quickToolbar = [];

    private void InitializeQuickToolbar()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = "自定义快速访问工具栏", IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(QuickToolbarCommand.Undo, "撤销", Symbol.Undo, UndoOperationAsync, () => CanUndoOperation);
        Add(QuickToolbarCommand.Redo, "恢复", Symbol.Redo, RedoOperationAsync, () => CanRedoOperation);
        Add(QuickToolbarCommand.Delete, "删除", Symbol.Delete, () => DeleteAsync(SelectedEntries()), () => HasSelection);
        Add(QuickToolbarCommand.Properties, "属性", Symbol.Document, () => ShowPropertiesAsync(ActiveRow), () => ActiveRow is not null || InFolder);
        Add(QuickToolbarCommand.NewFolder, "新建文件夹", Symbol.NewFolder, CreateFolderAsync, () => InFolder);
        Add(QuickToolbarCommand.Rename, "重命名", Symbol.Edit, RenameSelectionAsync, () => ActiveRow?.Entry is not null);
        Add(QuickToolbarCommand.NewWindow, "新建窗口", Symbol.NewWindow, () => { NewWindow(); return Task.CompletedTask; });
        var customize = RibbonControl("自定义快速访问工具栏", new FontIcon { Glyph = "\uE70D", FontSize = 10 }, 30);
        customize.Width = 24;
        customize.Flyout = menu;
        QuickButtons.Children.Add(customize);
        _workspace.ToolbarChanged += UpdateQuickToolbar;
        UpdateQuickToolbar();

        void Add(QuickToolbarCommand command, string label, Symbol icon, Func<Task> action, Func<bool>? enabled = null)
        {
            var button = IconButton(label, icon, action, enabled);
            var toggle = new ToggleMenuFlyoutItem { Text = label };
            toggle.Click += (_, _) =>
            {
                if (_closed) return;
                var commands = _workspace.ToolbarCommands;
                try { _workspace.SetToolbarCommands(toggle.IsChecked ? commands | command : commands & ~command); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    toggle.IsChecked = (commands & command) != 0;
                    ShowNotice("无法保存快速访问工具栏设置。");
                }
            };
            _quickToolbar.Add((command, button, toggle));
            QuickButtons.Children.Add(button);
            menu.Items.Add(toggle);
        }
    }

    private void UpdateQuickToolbar()
    {
        foreach (var (command, button, toggle) in _quickToolbar)
        {
            bool shown = (_workspace.ToolbarCommands & command) != 0;
            toggle.IsChecked = shown;
            button.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (command is QuickToolbarCommand.Undo or QuickToolbarCommand.Redo)
            {
                bool undo = command == QuickToolbarCommand.Undo;
                string label = (undo ? UndoLabel : RedoLabel) ?? toggle.Text;
                button.IsEnabled = undo ? CanUndoOperation : CanRedoOperation;
                AutomationProperties.SetName(button, label);
                ToolTipService.SetToolTip(button, label + (undo ? " (Ctrl+Z)" : " (Ctrl+Y)"));
            }
        }
    }
}
