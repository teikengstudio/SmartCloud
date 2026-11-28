using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using SmartCloud.Protocol;

namespace SmartCloud.Client;

public readonly record struct CloudFolder(Guid AccountId, long DiskId, long FolderId);
public sealed record CloudEntry(long Id, string Name, bool IsFolder, long? Size, string? Revision, string? Modified)
{
    public DateTime? Created { get; init; }
    public CloudEntryMetadata Metadata => new(Size, Created, CloudEntryMetadata.ParseTimestamp(Modified));
}

public readonly record struct CloudEntryMetadata(long? Size, DateTime? Created, DateTime? Modified)
{
    // Legacy listings report creation time even when there is no modification timestamp.
    public DateTime? GetListingDate() => Modified ?? Created;

    public DateTime? GetListingSortDate() => GetListingDate()?.ToUniversalTime();

    private static readonly string[] TimestampFormats =
        ["yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ssK"];

    internal static DateTime? ParseTimestamp(string? value) =>
        DateTime.TryParseExact(value?.Trim(), TimestampFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var date) && date != DateTime.MinValue ? date : null;
}

public sealed class CloudContent(AccountCatalog catalog, string? cacheRoot = null)
{
    private const int PageSize = 100;
    private readonly ConcurrentDictionary<CloudFolder, FolderState> folders = new();

    private sealed class FolderState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile IReadOnlyList<CloudEntry>? Snapshot;
    }

    public event Action<string>? Diagnostic;

    public IReadOnlyList<CloudEntry>? Cached(CloudFolder folder) =>
        folders.TryGetValue(folder, out var state) ? state.Snapshot : null;

    public Task<IReadOnlyList<CloudEntry>> RefreshAsync(CloudFolder folder, CancellationToken ct) =>
        RefreshAsync(folder, int.MaxValue, ct);

    /// <summary>Fails without replacing the cached listing when the entry limit is exceeded.</summary>
    public async Task<IReadOnlyList<CloudEntry>> RefreshAsync(CloudFolder folder, int maxEntries, CancellationToken ct)
    {
        ValidateFolder(folder);
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        var state = folders.GetOrAdd(folder, static _ => new FolderState());
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await SessionAsync(folder, ct).ConfigureAwait(false);
            var children = await ReadAsync("list folders", token =>
                session.ListChildFoldersAsync(folder.DiskId, folder.FolderId, token), ct).ConfigureAwait(false);
            var entries = new List<CloudEntry>();
            HashSet<long> seen = [];
            foreach (var row in Rows(children))
            {
                ct.ThrowIfCancellationRequested();
                var entry = Entry(row, isFolder: true);
                if (seen.Add(entry.Id)) Add(entry);
            }
            await foreach (var row in FileRowsAsync(session, folder, ct).ConfigureAwait(false))
                Add(Entry(row, isFolder: false));

            entries.Sort(static (a, b) =>
            {
                int order = b.IsFolder.CompareTo(a.IsFolder);
                if (order != 0) return order;
                order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return order != 0 ? order : a.Id.CompareTo(b.Id);
            });
            ct.ThrowIfCancellationRequested();
            if (state.Snapshot is { } previous && entries.SequenceEqual(previous)) return previous;
            IReadOnlyList<CloudEntry> snapshot = entries.AsReadOnly();
            state.Snapshot = snapshot;
            return snapshot;

            void Add(CloudEntry entry)
            {
                if (entries.Count == maxEntries)
                    throw new InvalidDataException("The folder exceeds the listing limit.");
                entries.Add(entry);
            }
        }
        finally { state.Gate.Release(); }
    }

    public async Task PrefetchChildrenAsync(CloudFolder parent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entries = Cached(parent) ?? await RefreshAsync(parent, ct).ConfigureAwait(false);
        foreach (var child in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!child.IsFolder || child.Id == parent.FolderId) continue;
            var folder = parent with { FolderId = child.Id };
            if (Cached(folder) is null)
                await RefreshInBackgroundAsync(folder, ct).ConfigureAwait(false);
        }
    }

    public async Task WarmSavedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var account in catalog.Accounts)
        {
            ct.ThrowIfCancellationRequested();
            if (!account.IsSaved) continue;
            try
            {
                var drives = await ReadAsync("list drives", token => catalog.GetDrivesAsync(account.Id, token), ct)
                    .ConfigureAwait(false);
                foreach (var drive in drives)
                    await RefreshInBackgroundAsync(new(account.Id, drive.DiskId, 0), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Report($"Saved-account warmup failed ({ex.GetType().Name}).");
            }
        }
    }

    /// <summary>Reads only displayable file properties; does not resolve or download the file's content.</summary>
    public async Task<CloudEntryMetadata> GetFileMetadataAsync(CloudFolder folder, CloudEntry file, CancellationToken ct)
    {
        ValidateFolder(folder);
        ArgumentNullException.ThrowIfNull(file);
        if (file.IsFolder || file.Id <= 0) throw new ArgumentException("Select a file.", nameof(file));

        var session = await SessionAsync(folder, ct).ConfigureAwait(false);
        var info = await ReadAsync("read file metadata", token => session.GetFileInfoAsync(file.Id, token), ct)
            .ConfigureAwait(false);
        var id = Field(info, "fileid");
        var name = Field(info, "filename");
        if ((id.ValueKind == JsonValueKind.Undefined && name.ValueKind == JsonValueKind.Undefined) ||
            !MatchesId(id, file.Id) || !MatchesId(Field(info, "diskid"), folder.DiskId) ||
            !MatchesId(Field(info, "folderid"), folder.FolderId) ||
            (name.ValueKind != JsonValueKind.Undefined &&
                (name.ValueKind != JsonValueKind.String || !name.ValueEquals(file.Name))))
            throw new InvalidDataException("The server metadata did not match the selected file.");

        var listing = file.Metadata;
        return new(Size(info) ?? listing.Size,
            CloudEntryMetadata.ParseTimestamp(Text(info, "createdate")) ?? listing.Created,
            CloudEntryMetadata.ParseTimestamp(ModifiedText(info)) ?? listing.Modified);

        static bool MatchesId(JsonElement value, long expected) =>
            value.ValueKind == JsonValueKind.Undefined || Integer(value) == expected;
    }

    /// <summary>Returns a local copy. Reusing a verified cached file does not report transfer progress.</summary>
    public Task<string> GetLocalPathAsync(CloudFolder folder, CloudEntry file, CancellationToken ct,
        IProgress<(long Received, long? Total)>? progress = null) =>
        DownloadLocalAsync(folder, file, preview: false, ct, progress);

    /// <summary>Returns a verified local copy at the original filename in the account's subject directory.</summary>
    public Task<string> GetPreviewPathAsync(CloudFolder folder, CloudEntry file, CancellationToken ct,
        IProgress<(long Received, long? Total)>? progress = null) =>
        DownloadLocalAsync(folder, file, preview: true, ct, progress);

    /// <summary>Prepares the subject's preview directory without following links or junctions.</summary>
    public static string GetPreviewDirectory(CloudAccount account)
    {
        string directory = PreviewDirectoryPath(account);
        ValidateLocalDirectory(directory, create: true);
        return directory;
    }

    private static string PreviewDirectoryPath(CloudAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolderOption.DoNotVerify);
        if (documents.Length == 0) throw new IOException("Documents is unavailable.");
        string subject = string.IsNullOrWhiteSpace(account.Subject) ? "未绑定科目" : account.Subject;
        ValidateSegment(subject);
        return Path.Combine(documents, "Yuwang", subject);
    }

    private static string DefaultTransferRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length == 0) throw new IOException("Local application data is unavailable.");
        return Path.Combine(local, "YuWang", "transfer-cache");
    }

    private async Task<string> DownloadLocalAsync(CloudFolder folder, CloudEntry file, bool preview,
        CancellationToken ct, IProgress<(long Received, long? Total)>? progress)
    {
        ValidateFolder(folder);
        ArgumentNullException.ThrowIfNull(file);
        if (file.IsFolder || file.Id <= 0) throw new ArgumentException("Select a file to download.", nameof(file));
        ValidateSegment(file.Name);
        var session = await SessionAsync(folder, ct).ConfigureAwait(false);
        JsonElement info;
        try
        {
            info = await ReadAsync("read file metadata", token => session.GetFileInfoAsync(file.Id, token), ct)
                .ConfigureAwait(false);
        }
        catch (SmartCloudProtocolException ex) when (ex.ModuleId == "3007")
        {
            throw new IOException("The server did not make the selected file available.", ex);
        }
        catch (HttpRequestException ex) when (Unavailable(ex))
        {
            throw new IOException("The server did not make the selected file available.", ex);
        }
        if (!MatchesLocation(info, folder, file.Id) ||
            Text(info, "filename") is { } name && !StringComparer.Ordinal.Equals(name, file.Name))
            throw new IOException("The selected file no longer matches the server listing. Refresh the folder and select it again.");
        Uri url = SourceUrl(info) ?? throw new IOException("No download source is available for the selected file.");
        long? expectedSize = Size(info) ?? file.Size;
        if (expectedSize == 0) throw new InvalidDataException("The selected file is listed as empty (0 bytes).");

        string? md5 = Digest(info);
        // Only a live content hash proves reuse. A timestamp, name, size, or a listing revision alone does not.
        ct.ThrowIfCancellationRequested();
        var previewAccount = preview ? EnrolledAccount(folder.AccountId) : null;
        string directory;
        if (previewAccount is not null)
            directory = PreviewDirectoryPath(previewAccount);
        else
        {
            string root = cacheRoot ?? DefaultTransferRoot();
            directory = Path.Combine(root.Replace('/', '\\'), folder.AccountId.ToString("N"), Number(folder.DiskId),
                Number(folder.FolderId), Number(file.Id), md5 ?? Guid.NewGuid().ToString("N"));
        }
        ValidateLocalDirectory(directory, create: true);
        string target = Path.Combine(directory, file.Name);
        if (preview && Attributes(target) is { } existing && !RegularFile(existing))
            throw new IOException("The preview destination is not a regular file.");
        string? cached = md5 is null ? null : preview
            ? (await IsReusableAsync(target, expectedSize, md5, ct).ConfigureAwait(false) ? target : null)
            : await FindDownloadAsync(target, expectedSize, md5, ct).ConfigureAwait(false);
        if (cached is not null)
        {
            if (previewAccount is not null)
            {
                ValidatePreviewAccount(previewAccount);
                ValidateLocalDirectory(directory, create: false);
            }
            Report("Reused a verified local download.");
            return cached;
        }

        try
        {
            string path = await ReadAsync("download file", token => SaveAsync(session, url, directory, target,
                expectedSize, md5, previewAccount, token, progress), ct).ConfigureAwait(false);
            Report("Saved a complete local download.");
            return path;
        }
        catch (HttpRequestException ex) when (Unavailable(ex))
        {
            throw new IOException("The download source is unavailable or access was denied by the server.", ex);
        }
        catch (ArgumentException ex) when (ex.ParamName == "fileUrl")
        {
            throw new IOException("The server did not supply an approved download source.", ex);
        }
    }

    private CloudAccount EnrolledAccount(Guid id) => catalog.Accounts.FirstOrDefault(account => account.Id == id)
        ?? throw new InvalidOperationException("The account is no longer enrolled.");

    private void ValidatePreviewAccount(CloudAccount account)
    {
        if (!StringComparer.Ordinal.Equals(account.Subject, EnrolledAccount(account.Id).Subject))
            throw new InvalidOperationException("The account's subject changed. Open the file again.");
    }

    public sealed record VerifiedUpload(CloudFolder Folder, CloudEntry Entry, long Length, string Digest);

    public Task UploadAsync(CloudFolder folder, string localPath, bool allowPlainFtp, CancellationToken ct,
        IProgress<(long Received, long? Total)>? progress = null) =>
        UploadCoreAsync(folder, localPath, allowPlainFtp, newFileOnly: false, expected: null, ct, progress);

    /// <summary>Copies into an unused name and returns a receipt only for a verified, newly registered file.</summary>
    public Task<VerifiedUpload> UploadNewFileAsync(CloudFolder folder, string localPath, bool allowPlainFtp,
        CancellationToken ct, VerifiedUpload? expected = null, IProgress<(long Received, long? Total)>? progress = null) =>
        UploadCoreAsync(folder, localPath, allowPlainFtp, newFileOnly: true, expected, ct, progress);

    public Task<bool> MatchesLocalUploadAsync(string localPath, VerifiedUpload upload, CancellationToken ct) =>
        IsReusableAsync(localPath, upload.Length, upload.Digest, ct);

    private async Task<VerifiedUpload> UploadCoreAsync(CloudFolder folder, string localPath, bool allowPlainFtp,
        bool newFileOnly, VerifiedUpload? expected, CancellationToken ct, IProgress<(long Received, long? Total)>? progress)
    {
        ValidateFolder(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        if (!allowPlainFtp) throw new InvalidOperationException("Legacy plaintext FTP must be explicitly enabled on a trusted network.");
        localPath = localPath.Replace('/', '\\');
        string name = Path.GetFileName(localPath);
        ValidateSegment(name);
        ValidateLocalDirectory(Path.GetDirectoryName(localPath) ?? "", create: false);
        if (!RegularFile(Attributes(localPath))) throw new IOException("Select a regular local file to upload.");

        // Keep the source read-locked, including while the protocol opens it again for FTP.
        await using var source = OpenRead(localPath);
        long length = source.Length;
        string md5 = await HashAsync(source, ct).ConfigureAwait(false);
        if (expected is not null && (expected.Folder != folder || expected.Entry.Name != name ||
            expected.Length != length || expected.Digest != md5))
            throw new IOException("The local copy no longer matches the original upload.");
        var session = await SessionAsync(folder, ct).ConfigureAwait(false);
        HashSet<long> previous = [];
        if (newFileOnly)
        {
            var before = await RefreshAsync(folder, ct).ConfigureAwait(false);
            if (before.Any(entry => StringComparer.OrdinalIgnoreCase.Equals(entry.Name, name)))
                throw new IOException("The destination already contains that name.");
            foreach (var entry in before)
                if (!entry.IsFolder) previous.Add(entry.Id);
        }
        else
        {
            await foreach (var row in FileRowsAsync(session, folder, ct).ConfigureAwait(false))
                previous.Add(RequiredId(row, "fileid"));
        }

        long? confirmedId = null;
        Exception? uploadError = null;
        ct.ThrowIfCancellationRequested();
        try
        {
            var reply = await session.UploadFileAsync(folder.DiskId, folder.FolderId, localPath, allowPlainFtp, ct, progress)
                .ConfigureAwait(false);
            confirmedId = RequiredId(reply, "fileid");
        }
        catch (SmartCloudProtocolException ex) when (ex.ModuleId != "3002")
        {
            throw; // A prerequisite module rejected the request before registration.
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            uploadError = ex;
            Report($"Upload did not return a confirmed registration ({ex.GetType().Name}); checking the destination without resending.");
        }

        try
        {
            if (newFileOnly && (confirmedId is not long registeredId || previous.Contains(registeredId)))
                throw new IOException("Registration did not confirm an ID that was absent before the copy.");

            // Registration may not be immediately visible. Retry only readback, never the upload itself.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt != 0) await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
                await foreach (var row in FileRowsAsync(session, folder, ct).ConfigureAwait(false))
                {
                    long id = RequiredId(row, "fileid");
                    if (confirmedId is long registered ? id != registered : previous.Contains(id)) continue;
                    if (!StringComparer.Ordinal.Equals(Text(row, "filename"), name) || Size(row) is long n && n != length)
                        continue;
                    bool matches;
                    try
                    {
                        matches = await VerifyUploadAsync(session, folder, row, id, name, length, md5, ct, requireLive: newFileOnly)
                            .ConfigureAwait(false);
                    }
                    catch (SmartCloudProtocolException ex) when (ex.ModuleId == "3007") { continue; }
                    catch (HttpRequestException ex) when (Unavailable(ex)) { continue; }
                    if (!matches) continue;
                    if (!newFileOnly)
                    {
                        Report("Upload verified by destination name, size and content hash.");
                        return new(folder, Entry(row, isFolder: false), length, md5);
                    }
                    var entry = Entry(row, isFolder: false);
                    var after = await RefreshAsync(folder, ct).ConfigureAwait(false);
                    if (!after.Contains(entry) || after.Count(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, name)) != 1)
                        continue;
                    Report("Copy verified by its new registration, destination name and content hash.");
                    return new(folder, entry, length, md5);
                }
            }
        }
        catch (Exception ex)
        {
            Report($"Upload readback failed ({ex.GetType().Name}).");
            uploadError ??= ex;
        }
        throw new IOException("Upload outcome is indeterminate: the destination could not confirm the exact file. Refresh and check before trying again.",
            uploadError);
    }

    /// <summary>Revalidates the copy by its exact listing and live digest or bytes before deleting its registration.</summary>
    public async Task VerifyCopiedFileAsync(VerifiedUpload upload, bool delete, CancellationToken ct)
    {
        var folder = upload.Folder;
        var entry = upload.Entry;
        var listing = await RefreshAsync(folder, ct).ConfigureAwait(false);
        if (entry.IsFolder || !listing.Contains(entry) ||
            listing.Count(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, entry.Name)) != 1)
            throw new IOException("The copied item changed or is ambiguous.");

        var session = await SessionAsync(folder, ct).ConfigureAwait(false);
        if (!await VerifyUploadAsync(session, folder, default, entry.Id, entry.Name, upload.Length, upload.Digest, ct,
            requireLive: true).ConfigureAwait(false))
            throw new IOException("The copied item no longer matches its uploaded content.");
        if (delete)
            await session.DeleteFileAsync(entry.Id, ct).ConfigureAwait(false);
    }

    public async Task DeleteFileAsync(CloudFolder folder, CloudEntry entry, CancellationToken ct)
    {
        ValidateFolder(folder);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsFolder || entry.Id <= 0) throw new ArgumentException("Select a file to delete.", nameof(entry));
        var session = await SessionAsync(folder, ct).ConfigureAwait(false);
        await foreach (var row in FileRowsAsync(session, folder, ct).ConfigureAwait(false))
        {
            if (RequiredId(row, "fileid") != entry.Id) continue;
            if (Entry(row, isFolder: false) != entry)
                throw new IOException("The selected item changed. Refresh and select it again.");
            var info = await ReadAsync("verify selected file", token => session.GetFileInfoAsync(entry.Id, token), ct)
                .ConfigureAwait(false);
            if (!MatchesLocation(info, folder, entry.Id) || Text(info, "filename") != entry.Name)
                throw new IOException("The selected item is no longer in this folder.");
            await session.DeleteFileAsync(entry.Id, ct).ConfigureAwait(false);
            return;
        }
        throw new IOException("The selected item is no longer listed.");
    }

    private async Task<bool> VerifyUploadAsync(SmartCloudSession session, CloudFolder folder, JsonElement row, long id,
        string name, long length, string md5, CancellationToken ct, bool requireLive = false)
    {
        var info = await ReadAsync("verify uploaded file", token => session.GetFileInfoAsync(id, token), ct)
            .ConfigureAwait(false);
        if (!MatchesLocation(info, folder, id) || (Size(info) ?? Size(row)) is long liveSize && liveSize != length ||
            (!requireLive && Size(info) is null && Size(row) is null) ||
            (Text(info, "filename") is { } actualName ? !StringComparer.Ordinal.Equals(actualName, name) : requireLive)) return false;
        if ((Digest(info) ?? (requireLive ? null : Digest(row))) is { } digest) return digest == md5;
        if (SourceUrl(info) is not { } url) return false;
        return await ReadAsync("verify uploaded bytes", async token =>
        {
            using var hash = MD5.Create();
            await using var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            await session.DownloadAsync(url, output, token, expectedLength: length).ConfigureAwait(false);
            await output.FlushFinalBlockAsync(token).ConfigureAwait(false);
            return Convert.ToHexStringLower(hash.Hash!) == md5;
        }, ct).ConfigureAwait(false);
    }

    private async Task<string> SaveAsync(SmartCloudSession session, Uri url, string directory, string target,
        long? expectedSize, string? md5, CloudAccount? previewAccount, CancellationToken ct,
        IProgress<(long Received, long? Total)>? progress)
    {
        string temp = Path.Combine(directory, $".{Guid.NewGuid():N}.partial");
        bool ownsTemp = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemp = true;
                await session.DownloadAsync(url, output, ct, progress, expectedLength: expectedSize).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                if (output.Length == 0) throw new InvalidDataException("The download source returned an empty file (0 bytes).");
                if (expectedSize is long length && output.Length != length)
                    throw new InvalidDataException($"The download size did not match: expected {length} bytes, received {output.Length} bytes.");
                if (md5 is not null)
                {
                    output.Position = 0;
                    if (await HashAsync(output, ct).ConfigureAwait(false) != md5)
                        throw new InvalidDataException("The downloaded bytes did not match the server's content hash.");
                }
            }
            ct.ThrowIfCancellationRequested();
            ValidateLocalDirectory(directory, create: false);
            if (!RegularFile(Attributes(temp))) throw new IOException("The temporary download is no longer a regular file.");
            if (previewAccount is not null)
            {
                ValidatePreviewAccount(previewAccount);
                if (Attributes(target) is { } existing)
                {
                    if (!RegularFile(existing)) throw new IOException("The preview destination is not a regular file.");
                    if (md5 is null && expectedSize is null)
                        throw new IOException("Cannot verify the download well enough to replace the existing preview.");
                }
                File.Move(temp, target, overwrite: md5 is not null || expectedSize is not null);
                ownsTemp = false;
                return target;
            }
            try { File.Move(temp, target); }
            catch (IOException) when (Attributes(target) is not null)
            {
                if (md5 is not null && await IsReusableAsync(target, expectedSize, md5, ct).ConfigureAwait(false))
                    return target;
                // Do not replace an existing file, even if it was modified locally.
                var alternate = Path.Combine(directory, Guid.NewGuid().ToString("N"));
                ValidateLocalDirectory(alternate, create: true);
                target = Path.Combine(alternate, Path.GetFileName(target));
                ct.ThrowIfCancellationRequested();
                File.Move(temp, target);
            }
            ownsTemp = false;
            return target;
        }
        finally
        {
            if (ownsTemp)
            {
                try
                {
                    ValidateLocalDirectory(directory, create: false);
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Report($"Partial download cleanup failed ({ex.GetType().Name}).");
                }
            }
        }
    }

    private static async Task<string?> FindDownloadAsync(string path, long? expectedSize, string md5, CancellationToken ct)
    {
        if (await IsReusableAsync(path, expectedSize, md5, ct).ConfigureAwait(false)) return path;
        foreach (string alternate in Directory.EnumerateDirectories(Path.GetDirectoryName(path)!))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(alternate), "N", out _) ||
                Attributes(alternate) is not { } attributes ||
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) continue;
            string candidate = Path.Combine(alternate, Path.GetFileName(path));
            if (await IsReusableAsync(candidate, expectedSize, md5, ct).ConfigureAwait(false)) return candidate;
        }
        return null;
    }

    private static async Task<bool> IsReusableAsync(string path, long? expectedSize, string md5, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!RegularFile(Attributes(path))) return false;
            await using var local = OpenRead(path);
            return local.Length != 0 && (expectedSize is null || local.Length == expectedSize) &&
                await HashAsync(local, ct).ConfigureAwait(false) == md5;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async IAsyncEnumerable<JsonElement> FileRowsAsync(SmartCloudSession session, CloudFolder folder,
        [EnumeratorCancellation] CancellationToken ct)
    {
        HashSet<long> seen = [];
        for (int page = 0; ; page = checked(page + 1))
        {
            var rows = Rows(await ReadAsync("list files", token =>
                session.ListFilesAsync(folder.DiskId, folder.FolderId, page, PageSize, token), ct).ConfigureAwait(false));
            int count = 0, added = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                count++;
                if (!seen.Add(RequiredId(row, "fileid"))) continue;
                added++;
                yield return row;
            }
            if (count < PageSize) yield break;
            if (added == 0) throw new InvalidDataException("The server repeated a file listing page.");
        }
    }

    private async Task RefreshInBackgroundAsync(CloudFolder folder, CancellationToken ct)
    {
        try { await RefreshAsync(folder, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Report($"Background folder refresh failed ({ex.GetType().Name}).");
        }
    }

    private Task<SmartCloudSession> SessionAsync(CloudFolder folder, CancellationToken ct) =>
        catalog.GetSessionAsync(folder.AccountId, ct);

    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await read(ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                if (attempt == 3)
                    throw new IOException($"Temporary network failure while trying to {operation}. Check the connection and try again.", ex);
                Report($"Retrying {operation} after a network error ({ex.GetType().Name}).");
                await Task.Delay(200 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } => (int)code is 408 or 429 or 500 or 502 or 503 or 504,
        HttpRequestException http => http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
            HttpRequestError.ResponseEnded || http.InnerException is SocketException,
        HttpIOException http => http.HttpRequestError == HttpRequestError.ResponseEnded,
        IOException { InnerException: SocketException } or SocketException or TimeoutException or OperationCanceledException => true,
        _ => false
    };

    private static bool Unavailable(HttpRequestException ex) => ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static bool MatchesLocation(JsonElement row, CloudFolder folder, long id) =>
        (Integer(Field(row, "fileid")) ?? id) == id &&
        (Integer(Field(row, "diskid")) ?? folder.DiskId) == folder.DiskId &&
        (Integer(Field(row, "folderid")) ?? folder.FolderId) == folder.FolderId;

    private static Uri? SourceUrl(JsonElement row) => Text(row, "fileurl") is { } url &&
        Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var value) ? value : null;

    private static string? ModifiedText(JsonElement row)
    {
        var primary = Text(row, "modifydate");
        var alternate = Text(row, "modified");
        return alternate is null || (primary is not null && CloudEntryMetadata.ParseTimestamp(primary) is not null) ? primary : alternate;
    }

    private static CloudEntry Entry(JsonElement row, bool isFolder) => new(
        RequiredId(row, isFolder ? "folderid" : "fileid"), Text(row, isFolder ? "foldername" : "filename") ?? "",
        isFolder, isFolder ? null : Size(row), isFolder ? null : Digest(row) ?? Text(row, "versionid", allowNumber: true),
        ModifiedText(row))
    {
        Created = CloudEntryMetadata.ParseTimestamp(Text(row, "createdate")),
    };

    private static JsonElement.ArrayEnumerator Rows(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString()!.Trim();
            if (text.Length == 0) return default;
            try
            {
                using var parsed = JsonDocument.Parse(text);
                value = parsed.RootElement.Clone();
            }
            catch (JsonException ex) { throw new InvalidDataException("The server did not return a readable listing.", ex); }
        }
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray(),
            JsonValueKind.Null or JsonValueKind.Undefined => default,
            _ => throw new InvalidDataException("The server did not return a file or folder listing.")
        };
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement row, string key, bool allowNumber = false)
    {
        var value = Field(row, key);
        return value.ValueKind switch
        {
            JsonValueKind.String when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString(),
            JsonValueKind.Number when allowNumber => value.GetRawText(),
            _ => null
        };
    }

    private static long? Integer(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out long n) => n,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) => n,
        _ => null
    };

    private static long RequiredId(JsonElement row, string key) => Integer(Field(row, key)) is > 0 and long id ? id :
        throw new InvalidDataException("The server did not return a valid entry ID.");

    private static long? Size(JsonElement row) => Integer(Field(row, "filesize")) is >= 0 and long size ? size : null;

    private static string? Digest(JsonElement row)
    {
        string? value = Text(row, "md5") ?? Text(row, "filemd5");
        return value is { Length: 32 } && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : null;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> HashAsync(Stream stream, CancellationToken ct) =>
        Convert.ToHexStringLower(await MD5.HashDataAsync(stream, ct).ConfigureAwait(false));

    private static void ValidateFolder(CloudFolder folder)
    {
        if (folder.AccountId == Guid.Empty || folder.DiskId <= 0 || folder.FolderId < 0)
            throw new ArgumentException("Select a valid account and folder.", nameof(folder));
    }

    /// <summary>Requires a local Windows drive and checks every directory component for links or junctions.</summary>
    public static void ValidateLocalDirectory(string directory, bool create)
    {
        string? root = Path.GetPathRoot(directory);
        if (!Path.IsPathFullyQualified(directory) || root is not { Length: 3 } ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
            throw new IOException("Use a location on a local Windows drive.");
        string current = root;
        foreach (string segment in directory[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            ValidateSegment(segment);
            current = Path.Combine(current, segment);
            var attributes = Attributes(current);
            if (attributes is null && create)
            {
                Directory.CreateDirectory(current);
                attributes = Attributes(current);
            }
            if (attributes is not { } value || (value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("The local directory path is unavailable or crosses a link or junction.");
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool RegularFile(FileAttributes? attributes) => attributes is { } value &&
        (value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;

    internal static void ValidateSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name[^1] is ' ' or '.' ||
            name.Any(static c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw new ArgumentException("The name is not safe for a local Windows file or folder.");
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd(' ');
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (stem.Equals("CON", comparison) || stem.Equals("PRN", comparison) || stem.Equals("AUX", comparison) ||
            stem.Equals("NUL", comparison) || stem.Equals("CONIN$", comparison) || stem.Equals("CONOUT$", comparison) ||
            stem.Length == 4 && (stem[3] is (>= '0' and <= '9') or '\u00b9' or '\u00b2' or '\u00b3') &&
            (stem[..3].Equals("COM", comparison) || stem[..3].Equals("LPT", comparison)))
            throw new ArgumentException("The name is reserved by Windows.");
    }

    private void Report(string message)
    {
        try { Diagnostic?.Invoke(message); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Content diagnostic observer failed: {0}", ex.GetType().Name); }
    }
}
