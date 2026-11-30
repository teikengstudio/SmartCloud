// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SmartCloud.Client;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private sealed record SidebarTarget(CloudFolder Folder, SmartCloudCrumb[] Trail, CloudEntry? File = null)
    {
        public (CloudFolder Folder, long? FileId) Key => (Folder, File?.Id);
        public string Label => File?.Name ?? Trail[^1].Label;
        public string Glyph => File is not null ? FileGlyph : Folder.FolderId == 0 ? DriveGlyph : FolderGlyph;
    }

    // UI-thread state owned by the exact connection, not by endpoint, subject, or display name.
    private sealed class SidebarSession
    {
        public List<SidebarTarget> Pins { get; } = [];
        public List<SidebarTarget> Recent { get; } = [];
        public int Version { get; set; }
    }

    private static readonly ConditionalWeakTable<SmartCloudConnection, SidebarSession> SidebarSessions = new();
    private static SidebarSession GetSidebarSession(SmartCloudConnection connection) => SidebarSessions.GetValue(connection, static _ => new());
    private readonly HashSet<CloudFolder> _sidebarExpandedFolders = [];
    private readonly HashSet<Guid> _sidebarCollapsedAccounts = [];
    private readonly List<(Button Button, FontIcon Icon)> _sidebarDisclosures = [];
    private readonly List<Control> _sidebarButtons = [];
    private readonly Dictionary<CloudFolder, IReadOnlyList<CloudEntry>?> _sidebarSnapshots = [];
    private IReadOnlyList<SmartCloudRow> _sidebarAccounts = [];
    private IReadOnlyList<SmartCloudRow> _sidebarShared = [];
    private IReadOnlyList<CloudAccount> _sidebarCatalog = [];
    private SmartCloudConnection? _sidebarConnection;
    private SmartCloudCrumb[]? _sidebarTrail;
    private int _sidebarVersion = -1;
    private bool _sidebarHovered;
    private bool _sidebarQuickExpanded = true;
    private bool _sidebarComputerExpanded = true;
    private bool _sidebarSharedExpanded;
    private bool _sidebarRecentExpanded = true;
    private static readonly SolidColorBrush SidebarTransparent = new(Microsoft.UI.Colors.Transparent);
    private static readonly SolidColorBrush SidebarCurrent = new(Windows.UI.Color.FromArgb(38, 90, 147, 208));

    private SidebarTarget? GetSidebarTarget(SmartCloudRow row)
    {
        if (_closed || _connection is not { } connection)
            return null;
        if (row.Folder is { FolderId: 0 } root && connection.Catalog.Accounts.Any(account => account.Id == root.AccountId) &&
            connection.Drives(root.AccountId).Any(drive => drive.DiskId == root.DiskId))
            return new(root, [.. HomeTrail(), new(row.Label, root)]);
        if (row.Entry is not { } entry || entry.Id <= 0 || CurrentFolder is not { } parent ||
            !connection.Catalog.Accounts.Any(account => account.Id == parent.AccountId) ||
            connection.Content.Cached(parent)?.Contains(entry) != true)
            return null;
        if (!entry.IsFolder)
            return new(parent, _trail, entry);
        var child = parent with { FolderId = entry.Id };
        return _trail.Any(crumb => crumb.Folder == child) ? null : new(child, [.. _trail, new(entry.Name, child)]);
    }

    private bool CanPinQuickAccess(SmartCloudRow row) => GetSidebarTarget(row) is not null;

    private bool IsQuickAccessPinned(SmartCloudRow row) => GetSidebarTarget(row) is { } target && _connection is { } connection &&
        SidebarSessions.TryGetValue(connection, out var state) && state.Pins.Any(pin => pin.Key == target.Key);

    private Task PinQuickAccessAsync(SmartCloudRow row) => UpdateSidebarPinAsync(row, toggle: false);
    private Task ToggleQuickAccessAsync(SmartCloudRow row) => UpdateSidebarPinAsync(row, toggle: true);

    private void PinQuickAccess(CloudFolder address, SmartCloudCrumb[] trail, CloudEntry? entry)
    {
        if (_connection is { } connection && IsSidebarTrail(trail, address) &&
            (entry is null || entry is { IsFolder: false, Id: > 0 } && connection.Content.Cached(address)?.Contains(entry) == true))
            _ = SetSidebarPin(connection, new(address, trail, entry), toggle: false);
    }

    private static bool IsSidebarTrail(SmartCloudCrumb[] trail, CloudFolder folder)
    {
        if (trail.Length < 2 || trail[0].Folder is not null || trail[1].Folder is not { FolderId: 0 } || trail[^1].Folder != folder)
            return false;
        for (int i = 1; i < trail.Length; i++)
            if (trail[i].Folder is not { } crumb || crumb.AccountId != folder.AccountId || crumb.DiskId != folder.DiskId)
                return false;
        return true;
    }

    private Task UpdateSidebarPinAsync(SmartCloudRow row, bool toggle)
    {
        if (_connection is not { } connection || GetSidebarTarget(row) is not { } target)
            return Task.CompletedTask;
        return SetSidebarPin(connection, target, toggle);
    }

    private Task SetSidebarPin(SmartCloudConnection connection, SidebarTarget target, bool toggle)
    {
        if (!IsSidebarAccountActive(connection, target.Folder.AccountId))
            return Task.CompletedTask;
        var session = GetSidebarSession(connection);
        var index = session.Pins.FindIndex(pin => pin.Key == target.Key);
        if (index < 0)
            session.Pins.Add(target);
        else if (toggle)
            session.Pins.RemoveAt(index);
        else if (session.Pins[index].File == target.File && session.Pins[index].Trail.SequenceEqual(target.Trail))
            return Task.CompletedTask;
        else
            session.Pins[index] = target;
        SidebarSessionChanged(connection, session);
        return Task.CompletedTask;
    }

    private bool IsSidebarAccountActive(SmartCloudConnection connection, Guid id) => !_closed &&
        _connection == connection && connection.Catalog.Accounts.Any(account => account.Id == id);

    private static void SidebarSessionChanged(SmartCloudConnection connection, SidebarSession session)
    {
        session.Version++;
        connection.NotifyDataChanged();
    }

    private void NoteRecent(CloudFolder folder, SmartCloudCrumb[] trail, CloudEntry? entry)
    {
        if (!_closed && _connection is { } connection) NoteRecent(connection, folder, trail, entry);
    }

    internal static void NoteRecent(SmartCloudConnection connection, CloudFolder folder, SmartCloudCrumb[] trail, CloudEntry? entry)
    {
        if (!connection.Catalog.Accounts.Any(account => account.Id == folder.AccountId) ||
            !IsSidebarTrail(trail, folder) || entry is { IsFolder: true })
            return;
        var session = GetSidebarSession(connection);
        var target = new SidebarTarget(folder, trail, entry);
        if (session.Recent.Count > 0 && session.Recent[0].Key == target.Key && session.Recent[0].File == entry &&
            session.Recent[0].Trail.SequenceEqual(trail))
            return;
        session.Recent.RemoveAll(item => item.Key == target.Key);
        session.Recent.Insert(0, target);
        int accountCount = 0;
        session.Recent.RemoveAll(item => item.Folder.AccountId == folder.AccountId && ++accountCount > 20);
        SidebarSessionChanged(connection, session);
    }

    private Task RemoveSidebarItem(SmartCloudConnection connection, bool pinned, SidebarTarget? target = null, Guid? account = null)
    {
        if (!_closed && _connection == connection && SidebarSessions.TryGetValue(connection, out var session))
        {
            var items = pinned ? session.Pins : session.Recent;
            if (items.RemoveAll(item => target is not null ? item.Key == target.Key : account is null || item.Folder.AccountId == account) > 0)
                SidebarSessionChanged(connection, session);
        }
        return Task.CompletedTask;
    }

    private async Task OpenSidebarTargetAsync(SmartCloudConnection connection, SidebarTarget target)
    {
        if (!IsSidebarTrail(target.Trail, target.Folder) || !IsSidebarAccountActive(connection, target.Folder.AccountId) ||
            _navigation is not { } navigation)
            return;
        async Task ValidateShortcutAsync(CancellationToken ct)
        {
            if (!connection.Catalog.Accounts.Any(account => account.Id == target.Folder.AccountId))
                throw new IOException("The shortcut's enrollment no longer exists.");
            var root = target.Trail[1].Folder!.Value;
            var drives = connection.Drives(root.AccountId);
            if (!drives.Any(drive => drive.DiskId == root.DiskId))
                drives = await connection.ReadDrivesAsync(root.AccountId, ct).ConfigureAwait(false);
            if (!drives.Any(drive => drive.DiskId == root.DiskId))
                throw new IOException("The shortcut's drive is no longer available.");
            for (int i = 2; i < target.Trail.Length; i++)
            {
                var parent = target.Trail[i - 1].Folder!.Value;
                var child = target.Trail[i];
                bool ContainsChild(IReadOnlyList<CloudEntry>? entries) => entries?.Any(entry => entry.IsFolder &&
                    entry.Id == child.Folder!.Value.FolderId && StringComparer.Ordinal.Equals(entry.Name, child.Label)) == true;
                if (!ContainsChild(connection.Content.Cached(parent)) &&
                    !ContainsChild(await connection.Content.RefreshAsync(parent, ct).ConfigureAwait(false)))
                    throw new IOException("The shortcut's folder path is no longer available.");
            }
        }

        if (target.File is { } file)
        {
            await PreviewFileAsync(target.Folder, target.Trail, file, ValidateShortcutAsync);
            return;
        }

        if (await RunAsync(connection, "Refresh", async ct =>
        {
            await ValidateShortcutAsync(ct).ConfigureAwait(false);
            await connection.Content.RefreshAsync(target.Folder, ct).ConfigureAwait(false);
        }, navigation.Token) &&
            navigation == _navigation && IsSidebarAccountActive(connection, target.Folder.AccountId))
        {
            Navigate(target.Trail, refresh: false);
            NoteRecent(target.Folder, target.Trail, null);
        }
    }

    private void NavigationPane_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ShortcutsPanel.Visibility = e.NewSize.Width > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void RenderShortcuts(IReadOnlyList<SmartCloudRow> accounts, IReadOnlyList<SmartCloudRow> shared)
    {
        if (_sidebarVersion == -1)
        {
            ShortcutsPanel.PointerEntered += (_, _) => { _sidebarHovered = true; RevealSidebarChevrons(); };
            ShortcutsPanel.PointerExited += (_, _) => { _sidebarHovered = false; RevealSidebarChevrons(); };
        }
        var connection = _connection;
        var state = connection is null ? null : GetSidebarSession(connection);
        var catalog = connection?.Catalog.Accounts ?? [];
        var connectionChanged = connection != _sidebarConnection;
        if (connectionChanged)
        {
            _sidebarConnection = connection;
            _sidebarExpandedFolders.Clear();
            _sidebarCollapsedAccounts.Clear();
            _sidebarSharedExpanded = false;
        }
        var version = state?.Version ?? 0;
        if (!connectionChanged && _sidebarVersion == version && ReferenceEquals(_sidebarTrail, _trail) &&
            _sidebarAccounts.SequenceEqual(accounts) && _sidebarShared.SequenceEqual(shared) && _sidebarCatalog.SequenceEqual(catalog) &&
            (connection is null || _sidebarSnapshots.All(pair => ReferenceEquals(pair.Value, connection.Content.Cached(pair.Key)))))
            return;

        if (!ReferenceEquals(_sidebarTrail, _trail) && _trail.Length > 1)
        {
            if (shared.Any(row => row.Folder?.DiskId == _trail[1].Folder?.DiskId))
                _sidebarSharedExpanded = true;
            for (int i = 1; i < _trail.Length - 1; i++)
                if (_trail[i].Folder is { } parent)
                    _sidebarExpandedFolders.Add(parent);
        }
        _sidebarTrail = _trail;
        _sidebarVersion = version;
        _sidebarAccounts = accounts;
        _sidebarShared = shared;
        _sidebarCatalog = catalog;
        var enrolled = catalog.ToDictionary(account => account.Id);
        if (state is not null)
        {
            state.Pins.RemoveAll(item => !enrolled.ContainsKey(item.Folder.AccountId));
            state.Recent.RemoveAll(item => !enrolled.ContainsKey(item.Folder.AccountId));
        }

        object? focus = null;
        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control control &&
            control.FocusState == FocusState.Keyboard && _sidebarButtons.Contains(control))
            focus = control.Tag;
        _sidebarButtons.Clear();
        _sidebarDisclosures.Clear();
        _sidebarSnapshots.Clear();
        ShortcutsPanel.Children.Clear();

        var pins = AddSidebarGroup(ShortcutsPanel, "quick", "快速访问", "\uE718", 0, _sidebarQuickExpanded, value => _sidebarQuickExpanded = value);
        var drives = AddSidebarGroup(ShortcutsPanel, "computer", L("ThisPC"), ThisPcGlyph, 0, _sidebarComputerExpanded,
            value => _sidebarComputerExpanded = value, () => { Navigate(HomeTrail()); return Task.CompletedTask; }, selected: CurrentFolder is null);
        var recent = AddSidebarGroup(ShortcutsPanel, "recent", "最近访问", "\uE81C", 0, _sidebarRecentExpanded,
            value => _sidebarRecentExpanded = value, context: state?.Recent.Count > 0 && connection is not null
                ? menu => AddMenu(menu, "清空最近访问", Symbol.Clear, () => RemoveSidebarItem(connection, pinned: false)) : null);
        if (connection is not null && state is not null)
        {
            foreach (var item in state.Pins)
                AddSidebarShortcut(pins, connection, enrolled[item.Folder.AccountId], item, pinned: true, depth: 1);
            foreach (var row in accounts)
                AddSidebarDrive(drives, connection, row, depth: 1);
            if (shared.Count > 0)
            {
                var sharedDrive = AddSidebarGroup(drives, "shared", "共享云盘", DriveGlyph, 1, _sidebarSharedExpanded,
                    value => _sidebarSharedExpanded = value);
                foreach (var row in shared)
                    AddSidebarDrive(sharedDrive, connection, row, depth: 2);
                // If a shortcut enters this shared disk through a different enrollment, show that
                // exact branch too; never change the scope of the original presented drive.
                if (_trail.Length > 1 && _trail[1].Folder is { } active && !shared.Any(row => row.Folder == active) &&
                    enrolled.TryGetValue(active.AccountId, out var owner) &&
                    connection.Drives(active.AccountId).FirstOrDefault(drive => !drive.IsPersonal && drive.DiskId == active.DiskId) is { } scoped)
                    AddSidebarDrive(sharedDrive, connection, new($"{scoped.Name} · {AccountTitle(owner)}", DriveGlyph, null, active), depth: 2);
            }
            foreach (var group in state.Recent.GroupBy(item => item.Folder.AccountId))
            {
                var id = group.Key;
                var account = enrolled[id];
                var title = AccountTitle(account);
                if (catalog.Any(other => other.Id != id && AccountTitle(other) == title))
                    title = $"{title} · {account.LoginName}";
                var accountRecent = AddSidebarGroup(recent, id, title, AccountGlyph, 1, !_sidebarCollapsedAccounts.Contains(id),
                    value => { if (value) _sidebarCollapsedAccounts.Remove(id); else _sidebarCollapsedAccounts.Add(id); },
                    context: menu => AddMenu(menu, "清空此账户的最近访问", Symbol.Clear, () => RemoveSidebarItem(connection, pinned: false, account: id)));
                foreach (var item in group)
                    AddSidebarShortcut(accountRecent, connection, account, item, pinned: false, depth: 2);
            }
        }
        if (pins.Children.Count == 0)
            AddSidebarEmpty(pins, "暂无固定项目");
        if (recent.Children.Count == 0)
            AddSidebarEmpty(recent, "暂无最近访问");
        if (focus is not null)
            _sidebarButtons.FirstOrDefault(button => Equals(button.Tag, focus))?.Focus(FocusState.Keyboard);
    }

    private void AddSidebarDrive(StackPanel panel, SmartCloudConnection connection, SmartCloudRow row, int depth)
    {
        if (row.Folder is not { } folder)
        {
            var (_, button) = AddSidebarRow(panel, ("account", row.AccountId), row.Label, row.Glyph, depth,
                () => OpenRowAsync(row));
            button.ContextRequested += (_, e) => ShowHomeRowMenu(button, row, e);
            return;
        }
        AddSidebarFolder(panel, connection, new(folder, [.. HomeTrail(), new(row.Label, folder)]), depth, row);
    }

    private void AddSidebarFolder(StackPanel panel, SmartCloudConnection connection, SidebarTarget target, int depth, SmartCloudRow? drive = null)
    {
        var folder = target.Folder;
        var entries = connection.Content.Cached(folder);
        _sidebarSnapshots[folder] = entries;
        bool IsChild(CloudEntry entry) => entry.IsFolder && entry.Id > 0 && !target.Trail.Any(crumb => crumb.Folder?.FolderId == entry.Id);
        var (row, button) = AddSidebarRow(panel, ("tree", folder), target.Label, drive?.Glyph ?? target.Glyph, depth,
            drive is null ? () => OpenSidebarTargetAsync(connection, target) : () => OpenRowAsync(drive), selected: CurrentFolder == folder);
        if (drive is not null)
        {
            button.FontWeight = drive.DriveWeight;
            button.ContextRequested += (_, e) => ShowHomeRowMenu(button, drive, e);
        }
        else
            AddSidebarContext(button, menu =>
            {
                AddMenu(menu, "Open", Symbol.OpenFile, () => OpenSidebarTargetAsync(connection, target));
                bool pinned = GetSidebarSession(connection).Pins.Any(item => item.Key == target.Key);
                AddMenu(menu, pinned ? "从快速访问取消固定" : "固定到快速访问", Symbol.Pin,
                    () => SetSidebarPin(connection, target, toggle: true));
            });

        var activeChild = _trail.Length > target.Trail.Length && _trail[target.Trail.Length - 1].Folder == folder
            ? _trail[target.Trail.Length] : null;
        if (entries is not null && !entries.Any(IsChild) && activeChild is null)
            return;
        bool expanded = _sidebarExpandedFolders.Contains(folder);
        AddSidebarDisclosure(row, target.Label, expanded, async value =>
        {
            if (!IsSidebarAccountActive(connection, folder.AccountId))
                return;
            if (value)
                _sidebarExpandedFolders.Add(folder);
            else
                _sidebarExpandedFolders.Remove(folder);
            // Keep the trail marker when a user dismisses one of the current location's ancestors.
            _sidebarVersion = -2;
            RenderShortcuts(_sidebarAccounts, _sidebarShared);
            if (value && connection.Content.Cached(folder) is null && _navigation is { } navigation)
                await RunAsync(connection, "Refresh", ct => connection.Content.RefreshAsync(folder, ct), navigation.Token);
        });
        if (!expanded)
            return;
        if (entries is not null)
            foreach (var entry in entries)
                if (IsChild(entry))
                {
                    var child = folder with { FolderId = entry.Id };
                    AddSidebarFolder(panel, connection, new(child, [.. target.Trail, new(entry.Name, child)]), depth + 1);
                }
        if (activeChild?.Folder is { } active && entries?.Any(entry => IsChild(entry) && entry.Id == active.FolderId) != true)
            AddSidebarFolder(panel, connection, new(active, [.. target.Trail, activeChild]), depth + 1);
    }

    private void AddSidebarShortcut(StackPanel panel, SmartCloudConnection connection, CloudAccount account, SidebarTarget target, bool pinned, int depth)
    {
        var (_, button) = AddSidebarRow(panel, (pinned, target.Key), target.Label, target.Glyph, depth,
            () => OpenSidebarTargetAsync(connection, target));
        ToolTipService.SetToolTip(button, $"{AccountTitle(account)} · {string.Join(" › ", target.Trail.Skip(1).Select(crumb => crumb.Label))}" +
            (target.File is null ? string.Empty : $" › {target.File.Name}"));
        AddSidebarContext(button, menu =>
        {
            AddMenu(menu, target.File is null ? "Open" : "预览", target.File is null ? Symbol.OpenFile : Symbol.Preview,
                () => OpenSidebarTargetAsync(connection, target));
            if (!pinned)
            {
                bool alreadyPinned = GetSidebarSession(connection).Pins.Any(item => item.Key == target.Key);
                AddMenu(menu, alreadyPinned ? "从快速访问取消固定" : "固定到快速访问", Symbol.Pin,
                    () => SetSidebarPin(connection, target, toggle: true));
            }
            AddMenu(menu, pinned ? "从快速访问取消固定" : "从最近访问中移除", Symbol.Remove,
                () => RemoveSidebarItem(connection, pinned, target));
        });
    }

    private StackPanel AddSidebarGroup(StackPanel panel, object key, string title, string glyph, int depth, bool expanded,
        Action<bool> setExpanded, Func<Task>? open = null, Action<MenuFlyout>? context = null, bool selected = false)
    {
        var children = new StackPanel { Visibility = expanded ? Visibility.Visible : Visibility.Collapsed };
        void SetExpanded(bool value)
        {
            children.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            setExpanded(value);
        }
        Func<Task>? toggle = null;
        var (row, label) = AddSidebarRow(panel, key, title, glyph, depth, open ?? (() => toggle!()), selected);
        toggle = AddSidebarDisclosure(row, title, expanded, value => { SetExpanded(value); return Task.CompletedTask; });
        if (context is not null)
            AddSidebarContext(label, context);
        panel.Children.Add(children);
        return children;
    }

    private (Grid Row, Button Label) AddSidebarRow(StackPanel panel, object key, string text, string glyph, int depth,
        Func<Task> open, bool selected = false)
    {
        var row = new Grid { Padding = new Thickness(Math.Min(depth, 6) * 8, 0, 0, 0), Background = selected ? SidebarCurrent : SidebarTransparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        UIElement icon = glyph == FolderGlyph && ShellFileIcons.GetImage(string.Empty, folder: true) is { } shellIcon
            ? new Image { Source = shellIcon, Width = 16, Height = 16 }
            : new FontIcon { Glyph = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        var content = new Grid { ColumnSpacing = 6 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(icon);
        var label = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        var button = new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        StyleSidebarButton(button, key, text);
        if (selected)
            AutomationProperties.SetItemStatus(button, "当前位置");
        ToolTipService.SetToolTip(button, text);
        button.Click += async (_, _) => { if (!_closed) await open(); };
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        panel.Children.Add(row);
        return (row, button);
    }

    private void StyleSidebarButton(ButtonBase button, object key, string label)
    {
        button.Tag = key;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 27;
        button.MinWidth = 0;
        button.Padding = new Thickness(0);
        button.Background = SidebarTransparent;
        button.BorderThickness = new Thickness(0);
        AutomationProperties.SetName(button, label);
        _sidebarButtons.Add(button);
    }

    private Func<Task> AddSidebarDisclosure(Grid row, string label, bool expanded, Func<bool, Task> setExpanded)
    {
        var icon = new FontIcon { FontSize = 9 };
        var toggle = new Button { Content = icon };
        StyleSidebarButton(toggle, ("disclosure", ((Control)row.Children[0]).Tag), label);
        void Update()
        {
            icon.Glyph = expanded ? "\uE70D" : "\uE76C";
            AutomationProperties.SetName(toggle, $"{(expanded ? "折叠" : "展开")}{label}");
            icon.Opacity = _sidebarHovered || toggle.FocusState == FocusState.Keyboard ? 1 : 0;
        }
        Task Toggle()
        {
            expanded = !expanded;
            Update();
            return setExpanded(expanded);
        }
        toggle.Click += async (_, _) => await Toggle();
        toggle.GotFocus += (_, _) => Update();
        toggle.LostFocus += (_, _) => Update();
        Update();
        _sidebarDisclosures.Add((toggle, icon));
        row.Children.Insert(0, toggle);
        return Toggle;
    }

    private void RevealSidebarChevrons()
    {
        foreach (var (button, icon) in _sidebarDisclosures)
            icon.Opacity = _sidebarHovered || button.FocusState == FocusState.Keyboard ? 1 : 0;
    }

    private static void AddSidebarEmpty(StackPanel panel, string text) => panel.Children.Add(new TextBlock
    {
        Text = text,
        Margin = new Thickness(32, 2, 0, 4),
        Opacity = .7,
    });

    private static void AddSidebarContext(Button button, Action<MenuFlyout> build) => button.ContextRequested += (_, e) =>
    {
        if (!e.Handled)
        {
            var menu = new MenuFlyout();
            build(menu);
            ShowMenu(menu, button, e);
        }
    };
}
