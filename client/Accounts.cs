using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartCloud.Protocol;

namespace SmartCloud.Client;

public sealed record CloudAccount(Guid Id, string LoginName, string Nickname, string? Subject, bool IsSaved);
public sealed record CloudDrive(Guid AccountId, long DiskId, string Name, bool IsPersonal)
{
    public long? UsedBytes { get; init; }
}
public readonly record struct CloudStorageUsage(long? TotalBytes, long? UsedBytes);

/// <summary>Local enrollments and their process-owned sessions for one approved endpoint.</summary>
public sealed class AccountCatalog : IDisposable
{
    private readonly Uri endpoint;
    private readonly bool allowLegacyHttp;
    private readonly string directory;
    private readonly object sync = new();
    private readonly CancellationTokenSource shutdown = new();
    private Dictionary<Guid, Entry>? entries = new();
    private Dictionary<Guid, Entry> Entries => entries ?? throw new ObjectDisposedException(nameof(AccountCatalog));

    /// <summary>Redacted diagnostics, potentially on a worker thread. Observers must not block on catalog operations.</summary>
    public event Action<string>? Diagnostic;

    public AccountCatalog(Uri endpoint, bool allowLegacyHttp) : this(endpoint, allowLegacyHttp, null) { }

    public AccountCatalog(Uri endpoint, bool allowLegacyHttp, string? storageDirectory)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
            endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.Scheme == Uri.UriSchemeHttp && (endpoint.IsLoopback || allowLegacyHttp)))
            throw new ArgumentException("Use an absolute HTTPS endpoint or explicitly allow legacy HTTP.", nameof(endpoint));

        this.endpoint = endpoint;
        this.allowLegacyHttp = allowLegacyHttp;
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri)));
        if (storageDirectory is null)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0)
                throw new InvalidOperationException("Local application data is unavailable.");
            storageDirectory = Path.Combine(local, "YuWang", "accounts-v1");
        }
        directory = Path.Combine(Path.GetFullPath(storageDirectory), key);
        LoadSaved();
    }

    public IReadOnlyList<CloudAccount> Accounts
    {
        get
        {
            lock (sync)
            {
                return Entries.Values.Select(static entry => entry.Account).ToArray();
            }
        }
    }

    public async Task<CloudAccount> EnrollAsync(string loginName, string password, string? subject, bool save, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginName);
        ArgumentException.ThrowIfNullOrEmpty(password);
        loginName = loginName.Trim();
        var account = new CloudAccount(Guid.NewGuid(), loginName, loginName, NormalizeSubject(subject), save);
        CancellationTokenSource linked;
        lock (sync)
        {
            _ = Entries;
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        }

        using (linked)
        {
            linked.Token.ThrowIfCancellationRequested();
            SmartCloudSession session = await LoginAsync(account.LoginName, password, linked.Token).ConfigureAwait(false);
            try
            {
                account = account with { Nickname = Nickname(session, account.LoginName) };
                long? userId = UserId(session);
                byte[] protectedPassword = ProtectPassword(account, password);
                lock (sync)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    var current = Entries;
                    if (save)
                        Save(account, protectedPassword, userId, replace: false);
                    current.Add(account.Id, new Entry(account, protectedPassword, userId) { Session = session });
                }
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        Report("enroll completed");
        return account;
    }

    /// <summary>A null password keeps the existing credential. A null or blank subject clears the binding.</summary>
    public Task EditAsync(Guid id, string? password, string? subject, CancellationToken ct) =>
        EditAsync(id, password, subject, ct, loginName: null);

    /// <summary>Changing the login name requires a newly entered password.</summary>
    public async Task EditAsync(Guid id, string? password, string? subject, CancellationToken ct, string? loginName)
    {
        if (password is not null)
            ArgumentException.ThrowIfNullOrEmpty(password);
        if (loginName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(loginName);
        subject = NormalizeSubject(subject);

        using (var operation = await EnterAsync(id, ct).ConfigureAwait(false))
        {
            Entry entry = operation.Entry;
            var account = entry.Account with { Subject = subject, LoginName = loginName?.Trim() ?? entry.Account.LoginName };
            bool changedLogin = account.LoginName != entry.Account.LoginName;
            if (changedLogin && password is null)
                throw new ArgumentException("Enter a new password when changing the login name.", nameof(password));

            SmartCloudSession? replacement = null;
            try
            {
                byte[] protectedPassword = entry.ProtectedPassword;
                long? userId = entry.UserId;
                if (password is not null)
                {
                    replacement = await LoginAsync(account.LoginName, password, operation.Token).ConfigureAwait(false);
                    userId = VerifyUserId(entry, replacement, changedLogin);
                    account = account with { Nickname = Nickname(replacement, changedLogin ? account.LoginName : account.Nickname) };
                    protectedPassword = ProtectPassword(account, password);
                }

                SmartCloudSession? previous = null;
                lock (sync)
                {
                    EnsureCurrent(entry, operation.Token);
                    if (account.IsSaved && (account != entry.Account || replacement is not null))
                        Save(account, protectedPassword, userId, replace: true);
                    entry.Account = account;
                    entry.ProtectedPassword = protectedPassword;
                    entry.UserId = userId;
                    if (replacement is not null)
                    {
                        previous = entry.Session;
                        entry.Session = replacement;
                        replacement = null;
                    }
                }
                previous?.Dispose();
            }
            finally
            {
                replacement?.Dispose();
            }
        }
        Report("edit completed");
    }

    /// <summary>Deletes the local enrollment and retires its session; no remote mutation is sent.</summary>
    public void Remove(Guid id)
    {
        Entry entry;
        lock (sync)
        {
            var current = Entries;
            if (!current.TryGetValue(id, out var found))
                return;
            entry = found;
            if (entry.Account.IsSaved)
                File.Delete(FilePath(id));
            current.Remove(id);
        }
        entry.Retire();
        Report("remove completed");
    }

    /// <summary>The session is borrowed; do not dispose it. Credentials edits, removal or catalog disposal can retire it.</summary>
    public async Task<SmartCloudSession> GetSessionAsync(Guid id, CancellationToken ct)
    {
        using var operation = await EnterAsync(id, ct).ConfigureAwait(false);
        return await GetSessionCoreAsync(operation.Entry, operation.Token).ConfigureAwait(false);
    }

    public async Task<CloudDrive[]> GetDrivesAsync(Guid id, CancellationToken ct)
    {
        CloudDrive[] drives;
        using (var operation = await EnterAsync(id, ct).ConfigureAwait(false))
        {
            SmartCloudSession session = await GetSessionCoreAsync(operation.Entry, operation.Token).ConfigureAwait(false);
            drives = ReadDrives(id, await session.ListDisksAsync(operation.Token).ConfigureAwait(false));
            lock (sync)
            {
                EnsureCurrent(operation.Entry, operation.Token);
            }
        }
        Report("drives completed");
        return drives;
    }

    /// <summary>Reads the signed-in account's plan capacity in bytes, not an individual disk's allocation.</summary>
    public async Task<long?> GetStorageTotalBytesAsync(Guid id, CancellationToken ct)
    {
        using var operation = await EnterAsync(id, ct).ConfigureAwait(false);
        var entry = operation.Entry;
        SmartCloudSession session = await GetSessionCoreAsync(entry, operation.Token).ConfigureAwait(false);
        string password = UnprotectPassword(entry.Account, entry.ProtectedPassword);
        JsonElement data = await session.GetAccountDetailsAsync(password, operation.Token).ConfigureAwait(false);
        using var document = data.ValueKind == JsonValueKind.String ? JsonDocument.Parse(data.GetString()!) : null;
        if (document is not null)
            data = document.RootElement;
        lock (sync)
        {
            EnsureCurrent(entry, operation.Token);
            if (ReadId(Field(data, "userid")) is long reportedId && entry.UserId is long knownId && reportedId != knownId)
                throw new InvalidDataException("The account quota response did not match the signed-in account.");
        }
        // Module 2006's plan capacity is in KiB. Its usesize repeated unchanged in captures with different disk usage.
        const long bytesPerKiB = 1024;
        return ReadId(Field(data, "disksize")) is > 0 and <= long.MaxValue / bytesPerKiB and long total
            ? total * bytesPerKiB : null;
    }

    public Task CreateFolderAsync(Guid id, long diskId, long parentId, string name, CancellationToken ct) =>
        MutateNameAsync(NameMutation.CreateFolder, id, parentId, name, ct, diskId);

    public Task RenameFolderAsync(Guid id, long folderId, string name, CancellationToken ct) =>
        MutateNameAsync(NameMutation.RenameFolder, id, folderId, name, ct);

    public Task RenameFileAsync(Guid id, long fileId, string name, CancellationToken ct) =>
        MutateNameAsync(NameMutation.RenameFile, id, fileId, name, ct);

    private enum NameMutation { CreateFolder, RenameFolder, RenameFile }

    private async Task MutateNameAsync(NameMutation kind, Guid id, long itemId, string name, CancellationToken ct, long diskId = 0)
    {
        CloudContent.ValidateSegment(name);
        if (kind == NameMutation.CreateFolder)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(itemId);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(diskId);
        }
        else
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(itemId);

        using var operation = await EnterAsync(id, ct).ConfigureAwait(false);
        var token = operation.Token;
        var session = await GetSessionCoreAsync(operation.Entry, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var (request, module) = kind switch
        {
            NameMutation.CreateFolder => (session.CreateFolderAsync(diskId, itemId, name, token), "4001"),
            NameMutation.RenameFolder => (session.RenameFolderAsync(itemId, name, token), "4002"),
            NameMutation.RenameFile => (session.RenameFileAsync(itemId, name, token), "3004"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        ThrowIfMutationRejected(await request.ConfigureAwait(false), module);
        token.ThrowIfCancellationRequested();
    }

    private static void ThrowIfMutationRejected(JsonElement result, string module)
    {
        if (result.ValueKind == JsonValueKind.False || result.ValueKind == JsonValueKind.String &&
            result.GetString().AsSpan().Trim().Equals("failure".AsSpan(), StringComparison.OrdinalIgnoreCase))
            throw new SmartCloudProtocolException(module);
    }

    /// <summary>Deletes an explicitly selected folder from this account without exposing its password.</summary>
    public Task DeleteFolderAsync(Guid id, long folderId, CancellationToken ct) =>
        MutateAsync(MutationKind.DeleteFolder, id, folderId, ct);

    /// <summary>Moves an explicitly selected file to a destination in the same account.</summary>
    public Task MoveFileAsync(Guid id, long fileId, long toFolderId, long toDiskId, CancellationToken ct) =>
        MutateAsync(MutationKind.MoveFile, id, fileId, ct, toFolderId, toDiskId);

    /// <summary>Moves an explicitly selected folder to a destination in the same account.</summary>
    public Task MoveFolderAsync(Guid id, long folderId, long toFolderId, long toDiskId, CancellationToken ct) =>
        MutateAsync(MutationKind.MoveFolder, id, folderId, ct, toFolderId, toDiskId);

    private enum MutationKind { DeleteFolder, MoveFile, MoveFolder }

    private async Task MutateAsync(MutationKind kind, Guid id, long itemId, CancellationToken ct, long toFolderId = 0, long toDiskId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(itemId);
        if (kind != MutationKind.DeleteFolder)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(toFolderId);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toDiskId);
            if (kind == MutationKind.MoveFolder && itemId == toFolderId)
                throw new ArgumentException("A folder cannot be moved into itself.", nameof(toFolderId));
        }

        using var operation = await EnterAsync(id, ct).ConfigureAwait(false);
        Entry entry = operation.Entry;
        CancellationToken token = operation.Token;
        SmartCloudSession session = await GetSessionCoreAsync(entry, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string password = UnprotectPassword(entry.Account, entry.ProtectedPassword);
        var (request, module) = kind switch
        {
            MutationKind.DeleteFolder => (session.DeleteFolderAsync(itemId, password, token), "4003"),
            MutationKind.MoveFile => (session.MoveFileAsync(itemId, toFolderId, toDiskId, password, token), "3006"),
            MutationKind.MoveFolder => (session.MoveFolderAsync(itemId, toFolderId, toDiskId, password, token), "4004"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        ThrowIfMutationRejected(await request.ConfigureAwait(false), module);
    }

    public void Dispose()
    {
        Dictionary<Guid, Entry>? retired;
        lock (sync)
        {
            retired = entries;
            entries = null;
            Diagnostic = null;
        }
        if (retired is null)
            return;
        shutdown.Cancel();
        shutdown.Dispose();
        foreach (Entry entry in retired.Values)
            entry.Retire();
    }

    private async Task<SmartCloudSession> GetSessionCoreAsync(Entry entry, CancellationToken ct)
    {
        lock (sync)
        {
            EnsureCurrent(entry, ct);
            if (entry.Session is { } existing)
                return existing;
        }
        byte[] protectedPassword = entry.ProtectedPassword;
        string password = UnprotectPassword(entry.Account, protectedPassword);
        SmartCloudSession session = await LoginAsync(entry.Account.LoginName, password, ct).ConfigureAwait(false);
        try
        {
            var account = entry.Account with { Nickname = Nickname(session, entry.Account.Nickname) };
            long? userId = VerifyUserId(entry, session);
            lock (sync)
            {
                EnsureCurrent(entry, ct);
                if (account.IsSaved && (account != entry.Account || userId != entry.UserId))
                    Save(account, protectedPassword, userId, replace: true);
                entry.Account = account;
                entry.UserId = userId;
                entry.Session = session;
            }
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private async ValueTask<EntryOperation> EnterAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Entry entry;
        CancellationTokenSource linked;
        lock (sync)
        {
            if (!Entries.TryGetValue(id, out var found))
                throw new KeyNotFoundException("The account is not enrolled.");
            entry = found;
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Removed.Token);
        }
        try
        {
            await entry.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
            return new EntryOperation(entry, linked);
        }
        catch
        {
            linked.Dispose();
            throw;
        }
    }

    // Called under sync before publishing results so detached entries cannot overwrite or recreate saved files.
    private void EnsureCurrent(Entry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Entries.ContainsKey(entry.Account.Id))
            throw new OperationCanceledException("The account was removed.");
    }

    private async Task<SmartCloudSession> LoginAsync(string loginName, string password, CancellationToken ct)
    {
        const int maxRetries = 5;
        SmartCloudSession session;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                session = await SmartCloudSession.LoginAsync(endpoint, loginName, password, allowLegacyHttp, ct, ReportWire)
                    .ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (attempt < maxRetries && !ct.IsCancellationRequested && IsRetryableLoginFailure(ex))
            {
                Report($"login retry {attempt + 1} of {maxRetries} ({ex.GetType().Name})");
                await Task.Delay(250 << attempt, ct).ConfigureAwait(false);
            }
        }
        if (session.Account.ValueKind == JsonValueKind.Object)
            return session;
        session.Dispose();
        throw new InvalidDataException("SmartCloud login did not return an account profile.");
    }

    private static bool IsRetryableLoginFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => (int)code is 408 or 500 or 502 or 503 or 504,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded } => true,
        HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => true,
        OperationCanceledException { InnerException: TimeoutException } => true,
        // Module 2001's generic rejection does not distinguish invalid credentials from a server-side login failure.
        SmartCloudProtocolException { ModuleId: "2001" } => true,
        _ => false,
    };

    private static long? UserId(SmartCloudSession session) =>
        ReadId(Field(session.Account, "userid")) is > 0 and long id ? id : null;

    private static long? VerifyUserId(Entry entry, SmartCloudSession session, bool changedLogin = false)
    {
        long? userId = UserId(session);
        if (entry.UserId is long known ? userId != known : changedLogin)
            throw new InvalidOperationException("The login did not verify the same account. Enroll the other account separately.");
        return userId;
    }

    private static string Nickname(SmartCloudSession session, string fallback)
    {
        string? name = ReadText(Field(session.Account, "username"))?.Trim();
        return string.IsNullOrEmpty(name) ? fallback : name;
    }

    private static string? NormalizeSubject(string? subject) =>
        string.IsNullOrWhiteSpace(subject) ? null : subject.Trim().Normalize(NormalizationForm.FormC);

    private static CloudDrive[] ReadDrives(Guid accountId, JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String)
        {
            using var document = JsonDocument.Parse(data.GetString()!);
            return ReadDrivesArray(accountId, document.RootElement);
        }
        return ReadDrivesArray(accountId, data);
    }

    private static CloudDrive[] ReadDrivesArray(Guid accountId, JsonElement categories)
    {
        if (categories.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("SmartCloud did not return a drive category list.");

        int count = 0;
        foreach (var category in categories.EnumerateArray())
            if (IsPersonalCategory(category))
                count++;

        var found = new Dictionary<long, CloudDrive>();
        foreach (var category in categories.EnumerateArray())
        {
            if (Field(category, "disks") is not { ValueKind: JsonValueKind.Array } disks)
                continue;
            bool personal = count == 1 && IsPersonalCategory(category);
            foreach (var disk in disks.EnumerateArray())
            {
                long? id = ReadId(Field(disk, "diskid"));
                if (id is not > 0 || found.TryGetValue(id.Value, out var existing) && (!personal || existing.IsPersonal))
                    continue;
                string? name = ReadText(Field(disk, "diskname"));
                found[id.Value] = new CloudDrive(accountId, id.Value,
                    string.IsNullOrWhiteSpace(name) ? id.Value.ToString(CultureInfo.InvariantCulture) : name, personal)
                {
                    // Module 2002's usersize is scoped to this disk and already in bytes.
                    UsedBytes = personal && ReadId(Field(disk, "usersize")) is >= 0 and long used ? used : null,
                };
            }
        }
        return found.Values.ToArray();
    }

    private static bool IsPersonalCategory(JsonElement category) =>
        Field(category, "letter") is { ValueKind: JsonValueKind.String } letter && letter.ValueEquals("A"u8) &&
        Field(category, "typename") is { ValueKind: JsonValueKind.String } name && name.ValueEquals("我的云盘"u8);

    private static JsonElement Field(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadText(JsonElement data) => data.ValueKind == JsonValueKind.String ? data.GetString() : null;

    private static long? ReadId(JsonElement data) => data.ValueKind switch
    {
        JsonValueKind.Number when data.TryGetInt64(out long number) => number,
        JsonValueKind.String when long.TryParse(data.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) => number,
        _ => null,
    };

    private void LoadSaved()
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id) || id == Guid.Empty)
                    continue;
                try
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    var item = JsonSerializer.Deserialize<SavedAccount>(file);
                    if (item?.Account is { IsSaved: true } account && account.Id == id &&
                        !string.IsNullOrWhiteSpace(account.LoginName) && item.ProtectedPassword is { Length: > 0 } protectedPassword)
                    {
                        account = account with
                        {
                            Subject = NormalizeSubject(account.Subject),
                            Nickname = string.IsNullOrWhiteSpace(account.Nickname) ? account.LoginName : account.Nickname,
                        };
                        Entries.TryAdd(id, new Entry(account, protectedPassword, item.UserId));
                    }
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // A corrupt or inaccessible record must not prevent loading unrelated enrollments.
                    System.Diagnostics.Trace.TraceWarning("SmartCloud saved enrollment skipped ({0}).", error.GetType().Name);
                }
            }
        }
        catch (DirectoryNotFoundException) { }
    }

    private string FilePath(Guid id) => Path.Combine(directory, $"{id:N}.json");

    private void Save(CloudAccount account, byte[] protectedPassword, long? userId, bool replace)
    {
        Directory.CreateDirectory(directory);
        string path = FilePath(account.Id);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new SavedAccount(account, protectedPassword, userId));
                file.Flush(flushToDisk: true);
            }
            if (replace)
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private byte[] Entropy(CloudAccount account) => Encoding.UTF8.GetBytes($"{endpoint.AbsoluteUri}\n{account.Id:N}\n{account.LoginName}");

    private byte[] ProtectPassword(CloudAccount account, string password)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(password);
        try { return ProtectedData.Protect(bytes, Entropy(account), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private string UnprotectPassword(CloudAccount account, byte[] password)
    {
        byte[] bytes = ProtectedData.Unprotect(password, Entropy(account), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void ReportWire(SmartCloudDiagnostic info)
    {
        if (Diagnostic is { } listener)
            Notify(listener, $"protocol {info.Operation} {info.Phase} ({info.ElapsedMilliseconds} ms, status {info.StatusCode}, error {info.ErrorType})");
    }

    private void Report(string message)
    {
        if (Diagnostic is { } listener)
            Notify(listener, message);
    }

    private static void Notify(Action<string> listener, string message)
    {
        try { listener(message); }
        catch (Exception) { /* Diagnostics must not affect authenticated operations. */ }
    }

    private sealed record SavedAccount(CloudAccount Account, byte[] ProtectedPassword, long? UserId);

    private sealed class Entry(CloudAccount account, byte[] protectedPassword, long? userId)
    {
        public CloudAccount Account = account;
        // Temporary enrollments keep the DPAPI blob in this process only.
        public byte[] ProtectedPassword = protectedPassword;
        public long? UserId = userId;
        public SmartCloudSession? Session;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly CancellationTokenSource Removed = new();

        public void Retire()
        {
            Removed.Cancel();
            Removed.Dispose();
            Session?.Dispose();
            // The gate may still have waiters unwinding after cancellation; it never allocates a WaitHandle.
        }
    }

    private readonly struct EntryOperation(Entry entry, CancellationTokenSource linked) : IDisposable
    {
        public Entry Entry { get; } = entry;
        public CancellationToken Token => linked.Token;

        public void Dispose()
        {
            linked.Dispose();
            Entry.Gate.Release();
        }
    }
}
