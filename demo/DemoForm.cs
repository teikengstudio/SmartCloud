using System.Globalization;
using System.Text.Json;
using SmartCloud.Protocol;

namespace SmartCloud.Demo;

internal sealed partial class DemoForm : Form
{
    private const int PageSize = 100;
    private readonly TextBox endpoint = new() { Width = 265, AccessibleName = "Endpoint URL" };
    private readonly TextBox account = new() { Width = 135, AccessibleName = "Account" };
    private readonly TextBox password = new() { Width = 135, AccessibleName = "Password", UseSystemPasswordChar = true };
    private readonly CheckBox legacyHttp = new() { Text = "Trust legacy HTTP (unencrypted)", AutoSize = true };
    private readonly CheckBox plainFtp = new() { Text = "Allow experimental plain FTP (unencrypted)", AutoSize = true };
    private readonly ComboBox disks = new() { Width = 145, AccessibleName = "Disk ID or discovered disk", DropDownStyle = ComboBoxStyle.DropDown };
    private readonly TextBox folder = new() { Width = 65, Text = "0", AccessibleName = "Folder ID (0 = root)" };
    private readonly TextBox keyword = new() { Width = 140, AccessibleName = "Search keyword" };
    private readonly Label pageLabel = Caption("No listing");
    private readonly ListView items = new() { View = View.Details, FullRowSelect = true, HideSelection = false, Dock = DockStyle.Fill, AccessibleName = "Folders and files" };
    private readonly Label status = Caption("Enter your endpoint and credentials to connect.");
    private readonly Label appendError = Caption("");
    private readonly TextBox liveLog = Output("Live diagnostic log");
    private readonly FlowLayoutPanel connection = Row();
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage browser = new("Browse");
    private readonly TabPage diagnostics = new("Diagnostics");
    private readonly Button stop = ButtonFor("Cancel operation");
    private readonly TableLayoutPanel browserGrid;
    private readonly Button accountDetails;
    private readonly Button serverTime;
    private readonly Button savedLogs;
    private readonly Button connect;
    private readonly Button disconnect;
    private readonly Button previous;
    private readonly Button next;
    private readonly Button launch;
    private SmartCloudSession? session;
    private CancellationTokenSource? active;
    private Listing? current;
    private readonly Dictionary<(long Disk, long Folder), long> parents = new();
    private bool more;
    private string? lastDownload;
    private string? note;

    public DemoForm()
    {
        Text = "SmartCloud Desktop Demo";
        Size = new Size(1140, 730);
        MinimumSize = new Size(775, 540);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        status.MaximumSize = new Size(620, 0);
        appendError.MaximumSize = new Size(700, 0);
        appendError.ForeColor = Color.Firebrick;
        appendError.Visible = false;
        connect = ActionButton("Login", LoginAsync);
        disconnect = ActionButton("Disconnect", _ => { Disconnect(); return Task.CompletedTask; });
        connection.Controls.AddRange([Caption("Endpoint URL"), endpoint, Caption("Account"), account, Caption("Password"), password, connect, disconnect, legacyHttp]);
        stop.Click += (_, _) => CancelActive();

        items.Columns.Add("Type", 94);
        items.Columns.Add("ID", 126);
        items.Columns.Add("Name", 550);
        items.ItemActivate += async (_, _) => { if (items.SelectedItems.Count == 1 && items.SelectedItems[0].Tag is Entry { IsFolder: true }) await RunAsync("Open folder", OpenFolderAsync); };
        Button parent = ActionButton("Parent folder", ParentAsync);
        previous = ActionButton("Previous page", ct => PageAsync(-1, ct));
        next = ActionButton("Next page", ct => PageAsync(1, ct));
        launch = ActionButton("Open last download…", OpenDownloadAsync);
        browserGrid = Grid(browser, items,
            Row(Caption("Disk ID"), disks, ActionButton("Discover disks", DiscoverDisksAsync), Caption("Folder ID (0 = root)"), folder,
                ActionButton("Browse", ct => LoadAsync(new Listing(Disk(), Folder(), null), 0, ct)),
                ActionButton("Open folder", OpenFolderAsync), parent),
            Row(Caption("Search keyword"), keyword, ActionButton("Search", ct => LoadAsync(new Listing(Disk(), Folder(), Required(keyword.Text.Trim(), "Enter a search keyword.")), 0, ct)),
                previous, next, pageLabel),
            Row(ActionButton("Download…", DownloadAsync), ActionButton("Batch download…", BatchDownloadAsync), launch,
                ActionButton("Details", DetailsAsync), ActionButton("Versions", VersionsAsync)),
            Row(ActionButton("Create folder…", CreateFolderAsync), ActionButton("Rename selected…", RenameAsync), ActionButton("Delete selected…", DeleteAsync),
                ActionButton("Move file by IDs…", ct => MoveAsync(false, ct)), ActionButton("Move folder by IDs…", ct => MoveAsync(true, ct)),
                Caption("Version changes: unverified")),
            Row(plainFtp, ActionButton("Experimental FTP upload…", UploadAsync), Caption("Share extraction: unmapped")));

        accountDetails = ActionButton("Account details…", AccountAsync);
        serverTime = ActionButton("Server time", ServerTimeAsync);
        savedLogs = ActionButton("Read saved JSONL", ReadLogAsync);
        Grid(diagnostics, liveLog, Row(accountDetails, serverTime, savedLogs),
            Row(Caption("Logs: Local AppData → SmartCloud → logs. The live view does not include payloads.")));
        tabs.TabPages.AddRange([browser, diagnostics]);
        Grid(this, tabs, connection, Row(stop, status), Row(appendError));
        RefreshButtons();
    }

    private static TableLayoutPanel Grid(Control owner, Control fill, params Control[] rows)
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows.Length + 1 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(rows[i], 0, i);
        }
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(fill, 0, rows.Length);
        owner.Controls.Add(grid);
        return grid;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, UseMnemonic = false, Margin = new Padding(4, 8, 4, 4) };
    private static Button ButtonFor(string text) => new() { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(3, 0, 3, 0) };
    private static TextBox Output(string name) => new() { AccessibleName = name, Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, MaxLength = 0, ScrollBars = ScrollBars.Both, WordWrap = false };

    private Button ActionButton(string caption, Func<CancellationToken, Task> action)
    {
        Button button = ButtonFor(caption);
        button.Click += async (_, _) => await RunAsync(caption, action);
        return button;
    }

    private void RefreshButtons()
    {
        bool idle = active is null;
        bool connected = session is not null;
        connection.Enabled = idle;
        connect.Enabled = endpoint.Enabled = account.Enabled = password.Enabled = legacyHttp.Enabled = !connected;
        disconnect.Enabled = connected;
        stop.Enabled = !idle;
        browserGrid.Enabled = idle && connected;
        accountDetails.Enabled = serverTime.Enabled = idle && connected;
        savedLogs.Enabled = idle;
        previous.Enabled = current is { Page: > 0 };
        next.Enabled = more;
        launch.Enabled = lastDownload is not null;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (active is not null)
        {
            CancelActive();
            e.Cancel = true;
            return;
        }
        password.Clear();
        session?.Dispose();
    }

    private SmartCloudSession Session => session ?? throw new InputError("Log in first.");

    private async Task LoginAsync(CancellationToken ct)
    {
        string secret = password.Text;
        password.Clear();
        password.ClearUndo();
        if (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out Uri? target) || target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
            (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp) || !target.AbsolutePath.EndsWith("/clientAPI.do", StringComparison.OrdinalIgnoreCase))
            throw new InputError("Enter the full HTTP(S) clientAPI.do endpoint, with no embedded credentials or fragment.");
        string login = Required(account.Text.Trim(), "Enter an account.");
        Required(secret, "Enter a password.");
        if (target.Scheme == Uri.UriSchemeHttp)
        {
            if (!legacyHttp.Checked) throw new InputError("Legacy HTTP requires explicit trust. Use HTTPS when available.");
            Confirm("Trusted legacy HTTP", "Use the entered endpoint without TLS? Continue only on a trusted network.");
        }
        session = await SmartCloudSession.LoginAsync(target, login, secret, legacyHttp.Checked, ct, Wire);
        note = "Connected. Discover disks or type a disk ID, then browse.";
    }

    private void Disconnect()
    {
        session?.Dispose();
        session = null;
        account.Clear();
        password.Clear();
        legacyHttp.Checked = plainFtp.Checked = false;
        disks.Items.Clear();
        disks.Text = keyword.Text = "";
        folder.Text = "0";
        items.Items.Clear();
        current = null;
        parents.Clear();
        more = false;
        lastDownload = null;
        pageLabel.Text = "No listing";
    }

    private long Disk() => disks.SelectedItem is Entry selected && disks.Text == selected.ToString() ? selected.Id : Id(disks.Text, "Enter a positive disk ID.");
    private long Folder() => Id(folder.Text, "Enter a non-negative folder ID (0 = root).", root: true);

    private async Task DiscoverDisksAsync(CancellationToken ct)
    {
        Entry[] found = Entries(await Session.ListDisksAsync(ct), "disk");
        long? keep = disks.SelectedItem is Entry previousDisk ? previousDisk.Id : ParseInteger(disks.Text);
        string old = disks.Text;
        disks.Items.Clear();
        disks.Items.AddRange(found);
        int selected = keep is long id ? Array.FindIndex(found, item => item.Id == id) : -1;
        if (selected >= 0) disks.SelectedIndex = selected;
        else if (old.Length == 0 && found.Length > 0) disks.SelectedIndex = 0;
        else disks.Text = old;
        note = found.Length == 0 ? "No disk IDs recognized in 2002. Enter a disk ID manually." : $"Found {found.Length} disk(s). Select one or type a disk ID.";
    }

    private async Task LoadAsync(Listing query, int page, CancellationToken ct)
    {
        Entry[] folders = query.Keyword is null ? Entries(await Session.ListChildFoldersAsync(query.Disk, query.Folder, ct), "folder") : [];
        JsonElement files = query.Keyword is null
            ? await Session.ListFilesAsync(query.Disk, query.Folder, page, PageSize, ct)
            : await Session.SearchAsync(query.Disk, query.Folder, "", query.Keyword, "filename", page, PageSize, ct);
        Entry[] entries = Entries(files, "file");
        if (page > 0 && entries.Length == 0)
        {
            more = false;
            note = "No further file results. The current page is unchanged.";
            return;
        }
        foreach (Entry child in folders) parents[(query.Disk, child.Id)] = query.Folder;
        current = query with { Page = page };
        more = entries.Length >= PageSize;
        disks.Text = query.Disk.ToString(CultureInfo.InvariantCulture);
        folder.Text = query.Folder.ToString(CultureInfo.InvariantCulture);
        keyword.Text = query.Keyword ?? "";
        items.BeginUpdate();
        try
        {
            items.Items.Clear();
            foreach (Entry entry in folders.Concat(entries))
                items.Items.Add(new ListViewItem([entry.IsFolder ? "Folder" : "File", entry.Id.ToString(CultureInfo.InvariantCulture), entry.Name]) { Tag = entry });
        }
        finally { items.EndUpdate(); }
        pageLabel.Text = $"{(query.Keyword is null ? "Browse" : "Search")} • page {(long)page + 1} • {folders.Length} folder(s), {entries.Length} file(s)";
    }

    private Task PageAsync(int delta, CancellationToken ct) => current is { } query ? LoadAsync(query, checked(query.Page + delta), ct) : throw new InputError("Browse or search first.");

    private Task OpenFolderAsync(CancellationToken ct)
    {
        Entry selected = Selection(isFolder: true);
        Listing source = current ?? throw new InputError("Browse first.");
        return LoadAsync(new Listing(source.Disk, selected.Id, null), 0, ct);
    }

    private async Task ParentAsync(CancellationToken ct)
    {
        long diskId = Disk(), folderId = Folder();
        if (folderId == 0) throw new InputError("This is already the root folder.");
        long? parentId = parents.TryGetValue((diskId, folderId), out long known)
            ? known : Integer(Field(Structured(await Session.GetFolderInfoAsync(folderId, ct)), "parentid"));
        if (parentId is null or < 0 || parentId == folderId) throw new InputError("No valid parent ID was returned. Enter the parent folder ID manually.");
        await LoadAsync(new Listing(diskId, parentId.Value, null), 0, ct);
    }

    private async Task DetailsAsync(CancellationToken ct)
    {
        Entry entry = Selection();
        ShowData(entry.IsFolder ? "Folder details" : "File details", entry.IsFolder
            ? await Session.GetFolderInfoAsync(entry.Id, ct) : await Session.GetFileInfoAsync(entry.Id, ct));
    }

    private async Task VersionsAsync(CancellationToken ct) => ShowData("File versions (read only)", await Session.GetFileVersionsAsync(Selection(false).Id, ct));

    private async Task AccountAsync(CancellationToken ct)
    {
        string supplied = Required(Prompt("Account details", ("Password", true, ""))[0], "Enter your password.");
        JsonElement data = Structured(await Session.GetAccountDetailsAsync(supplied, ct));
        note = $"Account details returned ({data.ValueKind}); private values omitted.";
        ShowText("Account diagnostics", $"Account details (2006) succeeded.\r\nResponse kind: {data.ValueKind}\r\nLogin response kind: {Session.Account.ValueKind}\r\nServer info response kind: {Session.ServerInfo.ValueKind}\r\nPrivate account values are not shown or logged.");
    }

    private async Task ServerTimeAsync(CancellationToken ct)
    {
        JsonElement data = Structured(await Session.GetServerTimeAsync(ct));
        long? timestamp = Integer(data) ?? Integer(Field(data, "timestamp"));
        string? formatted = data.ValueKind == JsonValueKind.String && DateTime.TryParseExact(data.GetString(), "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) ? clock.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;
        ShowText("Server time (1005)", formatted ?? timestamp?.ToString(CultureInfo.InvariantCulture) ?? "The call succeeded, but the server time format was not recognized.");
    }

    private void ShowData(string title, JsonElement data)
    {
        var rows = DetailRows(data).Select(row => string.Join("\r\n", row));
        string text = string.Join("\r\n\r\n", rows);
        ShowText(title, text.Length == 0 ? "No recognized detail fields returned." : text);
    }

    private void ShowText(string title, string text)
    {
        using var dialog = new Form { Text = title, Size = new Size(840, 520), StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimizeBox = false };
        TextBox output = Output(title);
        output.Text = text;
        dialog.Controls.Add(output);
        dialog.ShowDialog(this);
    }

    private Entry Selection(bool? isFolder = null) => items.SelectedItems.Count == 1 && items.SelectedItems[0].Tag is Entry item && (isFolder is null || item.IsFolder == isFolder)
        ? item : throw new InputError(isFolder switch { true => "Select exactly one folder.", false => "Select exactly one file.", _ => "Select exactly one item." });

    private static long Id(string value, string hint, bool root = false) => ParseInteger(value) is long id && id >= (root ? 0 : 1) ? id : throw new InputError(hint);
    private static string Required(string value, string hint) => !string.IsNullOrWhiteSpace(value) ? value : throw new InputError(hint);
    private sealed class InputError(string hint) : Exception { public string Hint { get; } = hint; }
    private sealed record Listing(long Disk, long Folder, string? Keyword, int Page = 0);
    private sealed record Entry(long Id, string Name, bool IsFolder)
    {
        public override string ToString() => $"{Id} — {Name}";
    }
}
