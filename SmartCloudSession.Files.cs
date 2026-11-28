using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SmartCloud.Protocol;

public sealed partial class SmartCloudSession
{
    // Folder creation encodes the Windows path name; both rename commands take plain names.
    private static readonly Encoding LegacyNameEncoding = CodePagesEncodingProvider.Instance.GetEncoding(
        936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public async Task<JsonElement> SearchAsync(long diskId, long folderId, string fileType, string keyword,
        string orderBy, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileType);
        ArgumentNullException.ThrowIfNull(keyword);
        ArgumentNullException.ThrowIfNull(orderBy);
        ArgumentOutOfRangeException.ThrowIfNegative(page);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        JsonElement data = await SendAsync("3013", new
        {
            diskid = FormatFileCommandId(diskId, nameof(diskId)),
            folderid = FormatFileCommandId(folderId, nameof(folderId), allowRoot: true),
            filetype = fileType,
            keyword,
            orderby = orderBy,
            page,
            pagesize = pageSize
        }, cancellationToken).ConfigureAwait(false);
        return ReadStructuredData("3013", data, emptyList: true);
    }

    public Task<JsonElement> ListChildFoldersAsync(long diskId, long parentId, CancellationToken cancellationToken = default) =>
        SendAsync("4006", new
        {
            diskid = FormatFileCommandId(diskId, nameof(diskId)),
            parentid = FormatFileCommandId(parentId, nameof(parentId), allowRoot: true)
        }, cancellationToken);

    public Task<JsonElement> GetFolderInfoAsync(long folderId, CancellationToken cancellationToken = default) =>
        SendAsync("4005", new { folderid = FormatFileCommandId(folderId, nameof(folderId)) }, cancellationToken);

    public Task<JsonElement> CreateFolderAsync(long diskId, long parentId, string folderName,
        CancellationToken cancellationToken = default)
    {
        ValidateEntryName(folderName, nameof(folderName));
        return SendAsync("4001", new
        {
            loginname = LoginName,
            foldername = EncodeEntryName(folderName),
            diskid = FormatFileCommandId(diskId, nameof(diskId)),
            parentid = FormatFileCommandId(parentId, nameof(parentId), allowRoot: true),
            equip = "PC"
        }, cancellationToken);
    }

    public Task<JsonElement> RenameFolderAsync(long folderId, string newName, CancellationToken cancellationToken = default)
    {
        ValidateEntryName(newName, nameof(newName));
        return SendAsync("4002", new
        {
            loginname = LoginName,
            folderid = FormatFileCommandId(folderId, nameof(folderId)),
            newname = newName,
            equip = "PC"
        }, cancellationToken);
    }

    public Task<JsonElement> RenameFileAsync(long fileId, string fileName, CancellationToken cancellationToken = default)
    {
        ValidateEntryName(fileName, nameof(fileName));
        return SendAsync("3004", new
        {
            loginname = LoginName,
            fileid = FormatFileCommandId(fileId, nameof(fileId)),
            filename = fileName
        }, cancellationToken);
    }

    /// <summary>Registers a file whose bytes are already in the deployment's storage (legacy module 3002).</summary>
    /// <param name="savePath">The storage-relative path returned or computed by the deployment's binary transfer.</param>
    public Task<JsonElement> RegisterUploadedFileAsync(long diskId, long folderId, string fileName,
        int fileType, string savePath, string md5, long fileSize, int needCheck, CancellationToken cancellationToken = default)
    {
        ValidateEntryName(fileName, nameof(fileName));
        ArgumentException.ThrowIfNullOrWhiteSpace(savePath);
        ArgumentOutOfRangeException.ThrowIfNegative(fileType);
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        ArgumentOutOfRangeException.ThrowIfNegative(needCheck);
        return SendAsync("3002", new
        {
            loginname = LoginName,
            diskid = FormatFileCommandId(diskId, nameof(diskId)),
            folderid = FormatFileCommandId(folderId, nameof(folderId), allowRoot: true),
            filename = EncodeEntryName(fileName),
            filetype = fileType.ToString(CultureInfo.InvariantCulture),
            savepath = savePath,
            md5 = NormalizeMd5(md5),
            needcheck = needCheck.ToString(CultureInfo.InvariantCulture),
            filesize = fileSize,
            flag = "1",
            equip = "PC"
        }, cancellationToken);
    }

    public Task<JsonElement> GetFileVersionsAsync(long fileId, CancellationToken cancellationToken = default) =>
        SendAsync("3009", new { fileid = FormatFileCommandId(fileId, nameof(fileId)) }, cancellationToken);

    /// <summary>Raw experimental module 3018. The legacy request fields are known; its server-side effect is not confirmed.</summary>
    public Task<JsonElement> SendExperimental3018Async(string description, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(description);
        return SendAsync("3018", new { loginname = LoginName, descript = description, equip = "PC" }, cancellationToken);
    }

    /// <summary>Raw experimental module 3019. May mutate the supplied file ID; do not treat it as a confirmed delete operation.</summary>
    public Task<JsonElement> SendExperimental3019Async(long fileId, CancellationToken cancellationToken = default) =>
        SendAsync("3019", new
        {
            loginname = LoginName,
            fileid = FormatFileCommandId(fileId, nameof(fileId)),
            equip = "PC"
        }, cancellationToken);

    /// <summary>Queries legacy module 2004, observed in folder refresh. Its numeric-string result is not a file count.</summary>
    public Task<JsonElement> QueryFolderStateAsync(long diskId, long folderId, CancellationToken cancellationToken = default) =>
        SendAsync("2004", new
        {
            loginname = LoginName,
            diskid = FormatFileCommandId(diskId, nameof(diskId)),
            folderid = FormatFileCommandId(folderId, nameof(folderId), allowRoot: true)
        }, cancellationToken);

    public Task<JsonElement> DeleteFileAsync(long fileId, CancellationToken cancellationToken = default) =>
        SendAsync("3005", new
        {
            loginname = LoginName,
            fileid = FormatFileCommandId(fileId, nameof(fileId)),
            equip = "PC"
        }, cancellationToken);

    public Task<JsonElement> DeleteFolderAsync(long folderId, string password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return SendAsync("4003", new
        {
            loginname = LoginName,
            password,
            folderid = FormatFileCommandId(folderId, nameof(folderId)),
            equip = "PC"
        }, cancellationToken);
    }

    public Task<JsonElement> MoveFileAsync(long fileId, long toFolderId, long toDiskId, string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return SendAsync("3006", new
        {
            loginname = LoginName,
            password,
            fileid = FormatFileCommandId(fileId, nameof(fileId)),
            tofolderid = FormatFileCommandId(toFolderId, nameof(toFolderId), allowRoot: true),
            todiskid = FormatFileCommandId(toDiskId, nameof(toDiskId)),
            equip = "PC"
        }, cancellationToken);
    }

    public Task<JsonElement> MoveFolderAsync(long folderId, long toFolderId, long toDiskId, string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return SendAsync("4004", new
        {
            loginname = LoginName,
            password,
            folderid = FormatFileCommandId(folderId, nameof(folderId)),
            tofolderid = FormatFileCommandId(toFolderId, nameof(toFolderId), allowRoot: true),
            todiskid = FormatFileCommandId(toDiskId, nameof(toDiskId)),
            equip = "PC"
        }, cancellationToken);
    }

    private static string FormatFileCommandId(long id, string paramName, bool allowRoot = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(id, allowRoot ? 0L : 1L, paramName);
        return id.ToString(CultureInfo.InvariantCulture);
    }

    private static string EncodeEntryName(string name) => Convert.ToBase64String(LegacyNameEncoding.GetBytes(name));

    private static void ValidateEntryName(string name, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
        if (name is "." or "..")
            throw new ArgumentException("Use a file or folder name, not a path.", paramName);
        foreach (char character in name)
            if (char.IsControl(character) || "<>:\"/\\|?*".Contains(character))
                throw new ArgumentException("The name contains an invalid character.", paramName);
    }
}
