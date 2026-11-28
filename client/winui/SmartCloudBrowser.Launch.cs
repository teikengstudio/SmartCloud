using System.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartCloud.Client;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private readonly DesktopLaunch? _launch;
    private readonly TaskCompletionSource _browserReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DesktopUpdate.Staged? _stagedUpdate;

    private async Task HandleLaunchAsync(DesktopLaunch request)
    {
        if (request.Error is { } error) { ShowNotice(error); return; }
        if (request.Account is not null || request.RestoreAccount is not null || request.Path is not null)
            await OpenRequestedPathAsync(request);
        if (request.Update is { } package && !_closed)
        {
            try
            {
                var staged = await DesktopUpdate.StageAsync(package, request.UpdateHash,
                    sha256 => ConfirmUpdateHashAsync(package, sha256), _lifetime.Token);
                if (staged is null) return;
                if (_closed) { staged.Dispose(); return; }
                _stagedUpdate?.Dispose();
                _stagedUpdate = staged;
                Notify(DesktopNoticeKind.Update, "更新可安装", "安装后将重启并尝试恢复当前目录。", "安装", () =>
                {
                    if (_closed || _stagedUpdate != staged) return Task.CompletedTask;
                    DesktopUpdate.Install(staged, RestoreLocation());
                    _stagedUpdate = null;
                    DesktopApp.Instance.Quit();
                    return Task.CompletedTask;
                }, key: "update");
            }
            catch (OperationCanceledException) when (_closed) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or TimeoutException)
            {
                Notify(DesktopNoticeKind.Failure, "更新包无法准备", ex.Message);
            }
        }
    }

    private async Task<bool> ConfirmUpdateHashAsync(string package, string sha256)
    {
        var explanation = new TextBlock
        {
            Text = $"{package}\n\n请将下面的 SHA-256 与可信渠道发布的值比对。只有完全一致时才继续。",
            TextWrapping = TextWrapping.Wrap,
        };
        var hash = new TextBox
        {
            Header = "SHA-256",
            Text = sha256,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas")
        };
        var form = new StackPanel { Spacing = 8, Children = { explanation, hash } };
        return await ShowDialogAsync("核对更新包", form, "一致，继续") == ContentDialogResult.Primary;
    }

    private string[] RestoreLocation()
    {
        if (CurrentFolder is not { } folder || _connection?.Catalog.Accounts.Any(a => a.Id == folder.AccountId && a.IsSaved) != true) return [];
        string path = string.Join("\\", _trail.Skip(2).Select(crumb => crumb.Label));
        string[] root = ["--restore-account", folder.AccountId.ToString("D"), "--restore-disk", folder.DiskId.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        return path.Length == 0 ? root : [.. root, "--open", path];
    }

    private async Task ShowMissingAccountAsync(string alias, bool ambiguous = false)
    {
        string message = ambiguous ? $"有多个「{alias}」对应的已保存账户，请使用唯一的用户名。" : $"没有找到「{alias}」对应的已保存账户。";
        if (await ShowDialogAsync("未找到对应账户", new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, "立即登录", close: "确认") == ContentDialogResult.Primary)
        {
            if (_connection is null) Settings_Click(this, new RoutedEventArgs());
            else await EnrollAsync();
        }
    }

    private async Task<bool> OpenRequestedPathAsync(DesktopLaunch request, bool fromAddress = false)
    {
        const string invalid = "云盘路径无效。";
        const string unavailable = "无法找到或打开指定云盘路径。";
        var parts = SplitCloudPath(request.Path);
        if (parts is null || fromAddress && parts.Length == 0) { ShowNotice(invalid); return false; }
        string? alias = request.Account;
        int first = 0;
        bool rooted = parts.Length != 0 && parts[0] == L("ThisPC");
        if (rooted) first++;
        bool implicitRoot = request.RestoreAccount is null && alias is null && first < parts.Length;
        if (implicitRoot)
            alias = parts[first++];
        else if (alias is not null && rooted && first < parts.Length && NameEquals(alias, parts[first]))
            first++;
        if (rooted && alias is null && request.RestoreAccount is null)
        {
            if (fromAddress) Navigate(HomeTrail());
            return true;
        }

        bool shared = implicitRoot && CloudPathSyntax.IsSharedAlias(alias);
        bool staff = implicitRoot && CloudPathSyntax.IsStaffLogin(alias);
        if (fromAddress && !shared && !staff)
        {
            ShowNotice("路径必须以五位教职工号或三位共享云盘编号开头。");
            return false;
        }
        if (_connection is not { } connection || _navigation is not { } navigation)
        {
            if (alias is not null && !shared && !fromAddress) await ShowMissingAccountAsync(alias);
            else ShowNotice("SmartCloudNotConfigured");
            return false;
        }

        var eligible = connection.Catalog.Accounts.Where(account => fromAddress || account.IsSaved).ToArray();
        CloudAccount? account = null;
        long? sharedDisk = null;
        if (shared)
        {
            try { sharedDisk = SharedAliases(connection).FindDisk(int.Parse(alias!, CultureInfo.InvariantCulture)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                connection.Record("Read shared drive aliases", ex);
            }
            if (sharedDisk is null) { ShowNotice(unavailable); return false; }
        }
        else
        {
            var matches = request.RestoreAccount is { } id ? eligible.Where(a => a.Id == id).ToArray() :
                staff ? eligible.Where(a => a.LoginName == alias).ToArray() : MatchSavedAlias(connection, alias);
            if (matches.Length != 1)
            {
                if (fromAddress) ShowNotice(matches.Length > 1 ? "教职工号对应多个账户。" : unavailable);
                else if (alias is not null) await ShowMissingAccountAsync(alias, matches.Length > 1);
                return false;
            }
            account = matches[0];
        }

        SmartCloudCrumb[]? trail = null;
        CloudEntry? file = null;
        var current = CurrentFolder;
        if (!await RunAsync(connection, "打开指定路径", async ct =>
        {
            CloudDrive? drive;
            if (sharedDisk is long disk)
                drive = await FindSharedDriveAsync(connection, eligible, disk, current, ct).ConfigureAwait(false);
            else
            {
                var id = account!.Id;
                await connection.Catalog.GetSessionAsync(id, ct).ConfigureAwait(false);
                var drives = connection.Drives(id);
                if (drives.Length == 0) drives = await connection.ReadDrivesAsync(id, ct).ConfigureAwait(false);
                drive = request.RestoreDisk is { } exact ? drives.FirstOrDefault(d => d.DiskId == exact) : drives.FirstOrDefault(d => d.IsPersonal);
            }
            if (drive is null) throw new IOException("The requested drive was not found.");
            var folder = Root(drive);
            var crumbs = new List<SmartCloudCrumb> { HomeTrail()[0], new(drive.IsPersonal ? AccountTitle(account!) : drive.Name, folder) };
            for (int i = first; i < parts.Length; i++)
            {
                var rows = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false);
                var items = rows.Where(item => NameEquals(item.Name, parts[i])).Take(2).ToArray();
                if (items.Length != 1) throw new FileNotFoundException();
                var entry = items[0];
                if (!entry.IsFolder)
                {
                    if (i + 1 != parts.Length) throw new DirectoryNotFoundException();
                    file = entry;
                    break;
                }
                folder = folder with { FolderId = entry.Id };
                if (crumbs.Any(crumb => crumb.Folder == folder)) throw new IOException("Repeated cloud folder.");
                crumbs.Add(new(entry.Name, folder));
            }
            trail = [.. crumbs];
        }, navigation.Token, retry: () => _ = OpenRequestedPathAsync(request, fromAddress), error: unavailable) ||
            navigation != _navigation || trail is null || trail[^1].Folder is not { } target ||
            !connection.Catalog.Accounts.Any(a => a.Id == target.AccountId)) return false;

        if (fromAddress) EndAddressEdit();
        Navigate(trail);
        if (file is not null) await PreviewActivatedFileAsync(target, trail, file);
        else if (fromAddress) NoteRecent(target, trail, null);
        if (!fromAddress && request.Path is { } path && !_closed) ShowWelcome(path);
        return true;
    }

    private static async Task<CloudDrive?> FindSharedDriveAsync(SmartCloudConnection connection, CloudAccount[] eligible,
        long disk, CloudFolder? current, CancellationToken ct)
    {
        // Use the current enrollment when already on this disk; otherwise follow the home drive order.
        // Never try the requested file or folder under another enrollment if the chosen scope can't open it.
        foreach (var account in eligible.OrderByDescending(a => current is { } folder && folder.DiskId == disk && folder.AccountId == a.Id)
            .ThenBy(AccountTitle, StringComparer.CurrentCultureIgnoreCase))
        {
            var drives = connection.Drives(account.Id);
            if (drives.Length == 0)
            {
                try { drives = await connection.ReadDrivesAsync(account.Id, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
                {
                    connection.Record("Discover shared drive", ex);
                    continue;
                }
            }
            if (drives.FirstOrDefault(d => !d.IsPersonal && d.DiskId == disk) is { } drive)
            {
                await connection.Catalog.GetSessionAsync(account.Id, ct).ConfigureAwait(false);
                return drive;
            }
        }
        return null;
    }

    private static readonly ConditionalWeakTable<SmartCloudConnection, SharedPathAliases> AliasMaps = new();

    private static SharedPathAliases SharedAliases(SmartCloudConnection connection) => AliasMaps.GetValue(connection, static value =>
    {
        string endpoint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value.Endpoint.AbsoluteUri)));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length == 0) throw new IOException("Local application data is unavailable.");
        return new(Path.Combine(local, "YuWang", "shared-drive-aliases", endpoint + ".json"));
    });

    private static void RememberSharedAliases(SmartCloudConnection connection, HashSet<long> observed)
    {
        if (observed.Count == 0) return;
        try { SharedAliases(connection).Remember(observed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            connection.Record("Store shared drive aliases", ex);
        }
    }

    internal static CloudAccount[] MatchSavedAlias(SmartCloudConnection connection, string? alias)
    {
        var saved = connection.Catalog.Accounts.Where(account => account.IsSaved).ToArray();
        var login = saved.Where(account => NameEquals(account.LoginName, alias)).ToArray();
        return login.Length != 0 ? login : saved.Where(account => NameEquals(account.Nickname, alias) ||
            NameEquals(account.Subject, alias) || NameEquals(AccountTitle(account), alias)).ToArray();
    }

    internal static string[]? SplitCloudPath(string? value) => CloudPathSyntax.Split(value);

    private static bool NameEquals(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try { return StringComparer.OrdinalIgnoreCase.Equals(a.Trim().Normalize(NormalizationForm.FormC), b.Trim().Normalize(NormalizationForm.FormC)); }
        catch (ArgumentException) { return false; }
    }

    private void ShowWelcome(string path)
    {
        var actual = SplitCloudPath(path);
        foreach (var rule in DesktopPreferences.Shared.Current.WelcomeRules)
            if (actual is not null && SplitCloudPath(rule.Path) is { } expected && expected.Length == actual.Length &&
                expected.Zip(actual, NameEquals).All(equal => equal))
            {
                Notify(DesktopNoticeKind.Welcome, "欢迎", rule.Message, displayFor: TimeSpan.FromSeconds(15));
                break;
            }
    }

    internal async Task PreviewWhenLoadedAsync(LessonFile file)
    {
        if (_closed) return;
        await _browserReady.Task;
        if (!_closed && _connection is { } connection && connection.Catalog.Accounts.Any(a => a.Id == file.Folder.AccountId))
            await PreviewActivatedFileAsync(file.Folder, file.Trail, file.Entry);
    }
}
