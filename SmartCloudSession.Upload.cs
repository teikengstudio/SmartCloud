using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace SmartCloud.Protocol;

public sealed partial class SmartCloudSession
{
    /// <summary>Stages a local file with same-host legacy FTP, then registers it with module 3002.</summary>
    /// <remarks>The storage path and transfer sequence are reconstructed from the legacy client and historical HAR.
    /// FTP is plaintext. If registration fails after transfer, the diagnostic events distinguish that case;
    /// shared content-addressed files are not automatically deleted or overwritten.
    /// Progress reports bytes written to FTP, not registration. Reusing an existing object sends no bytes and reports no progress.</remarks>
    public async Task<JsonElement> UploadFileAsync(long diskId, long folderId, string localPath,
        bool allowPlainFtp = false, CancellationToken cancellationToken = default,
        IProgress<(long Received, long? Total)>? progress = null)
    {
        if (!allowPlainFtp)
            throw new InvalidOperationException("Legacy plaintext FTP must be explicitly enabled on a trusted network.");
        ArgumentException.ThrowIfNullOrWhiteSpace(localPath);
        FormatFileCommandId(diskId, nameof(diskId));
        FormatFileCommandId(folderId, nameof(folderId), allowRoot: true);
        string fileName = Path.GetFileName(localPath);
        ValidateEntryName(fileName, nameof(localPath));
        // Validate the legacy encoding before any remote write.
        LegacyNameEncoding.GetByteCount(fileName);
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension.Length is < 2 or > 11 || extension.AsSpan(1).ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789"))
            throw new ArgumentException("A supported storage filename must have an ASCII extension.", nameof(localPath));

        var ftp = new ProbeFtp(GetFtpEndpoint(), endpoint);
        await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string md5 = Convert.ToHexStringLower(await MD5.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
        long length = source.Length;
        source.Position = 0;
        int needCheck = await RetryUploadReadAsync(() => GetDiskUploadReviewAsync(diskId, cancellationToken), cancellationToken).ConfigureAwait(false);
        JsonElement time = await RetryUploadReadAsync(() => GetServerTimeAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        if (time.ValueKind != JsonValueKind.String || !DateTime.TryParseExact(time.GetString(), "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime serverTime))
            throw new InvalidDataException("Module 1005 did not return a usable server storage month.");
        string savePath = serverTime.ToString("yyyyMM", CultureInfo.InvariantCulture) + "/" + md5;
        string path = "file/" + savePath + extension;
        JsonElement exists = await RetryUploadReadAsync(() => CheckContentExistsAsync(md5, cancellationToken), cancellationToken).ConfigureAwait(false);
        bool noMatch = exists.ValueKind == JsonValueKind.String && exists.GetString() == "none" ||
            exists.ValueKind == JsonValueKind.Object && exists.TryGetProperty("exist", out JsonElement found) &&
            (found.ValueKind == JsonValueKind.False || found.ValueKind == JsonValueKind.String && found.GetString() is "false" or "0");

        long started = Stopwatch.GetTimestamp();
        try
        {
            long? remoteSize = await RetryUploadReadAsync(() => ftp.SizeAsync(path, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (remoteSize is null)
            {
                if (!noMatch)
                    throw new InvalidDataException("The MD5 lookup did not confirm a new object; no remote file was written.");
                int completionCode = await ftp.PutAsync(path, source, length, cancellationToken, progress).ConfigureAwait(false);
                Report("ftp.stage", "stored", started, completionCode);
                if (await RetryUploadReadAsync(() => ftp.SizeAsync(path, cancellationToken), cancellationToken).ConfigureAwait(false) != length)
                    throw new InvalidDataException("The FTP size after transfer did not match the local file.");
            }
            else if (remoteSize != length)
                throw new InvalidDataException("A differently sized content object already exists; it was not overwritten.");
            Report("ftp.stage", remoteSize is null ? "verified" : "existing", started, 213);
        }
        catch (Exception ex)
        {
            Report("ftp.stage", "failed", started, ex is ProbeFtpException { Code: > 0 } error ? error.Code : null, ex);
            throw;
        }

        // The captured PDF request used type 3; the server canonicalized it to document type 4.
        JsonElement data = await RegisterUploadedFileAsync(diskId, folderId, fileName, UploadType(extension),
            savePath, md5, length, needCheck, cancellationToken).ConfigureAwait(false);
        data = ReadStructuredData("3002", data);
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("fileid", out JsonElement id) || ReadInteger(id) is not > 0)
            throw new InvalidDataException("Module 3002 did not confirm the registered file ID.");
        return data;
    }

    private async Task<T> RetryUploadReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            long started = Stopwatch.GetTimestamp();
            try { return await read().ConfigureAwait(false); }
            catch (Exception ex) when (attempt < 2 && !cancellationToken.IsCancellationRequested && IsTransientUploadRead(ex))
            {
                Report("upload.preflight", "retry", started, null, ex);
                await Task.Delay(TimeSpan.FromMilliseconds(250 << attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientUploadRead(Exception error) => error switch
    {
        HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests or
            System.Net.HttpStatusCode.InternalServerError or System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or
            System.Net.HttpStatusCode.GatewayTimeout } => true,
        OperationCanceledException { InnerException: TimeoutException } => true,
        ProbeFtpException { Code: 0 or 421 or 425 or 426 or 450 or 451 or 452 } => true,
        _ => false
    };

    private Uri GetFtpEndpoint()
    {
        if (ServerInfo.ValueKind == JsonValueKind.Object)
        {
            foreach (string field in (string[])["n1", "w1"])
                if (ServerInfo.TryGetProperty(field, out JsonElement data) && data.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(data.GetString(), UriKind.Absolute, out Uri? ftp))
                    return ftp;
        }
        throw new InvalidDataException("Module 1001 did not provide a usable FTP endpoint.");
    }

    private async Task<int> GetDiskUploadReviewAsync(long diskId, CancellationToken cancellationToken)
    {
        JsonElement categories = await ListDisksAsync(cancellationToken).ConfigureAwait(false);
        if (categories.ValueKind == JsonValueKind.Array)
            foreach (JsonElement category in categories.EnumerateArray())
                if (category.ValueKind == JsonValueKind.Object && category.TryGetProperty("disks", out JsonElement disks) &&
                    disks.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement disk in disks.EnumerateArray())
                        if (disk.ValueKind == JsonValueKind.Object && disk.TryGetProperty("diskid", out JsonElement id) &&
                            ReadInteger(id) == diskId && disk.TryGetProperty("needcheck", out JsonElement review) &&
                            ReadInteger(review) is >= 0 and <= int.MaxValue and long value)
                            return (int)value;
        throw new InvalidDataException("Module 2002 did not provide upload review policy for the selected disk.");
    }

    private static int UploadType(string extension) => extension switch
    {
        ".bmp" or ".jpg" or ".jpeg" or ".png" or ".pcx" or ".psd" or ".webp" or ".gif" or ".ico" => 1,
        ".mp4" or ".wmv" or ".flv" or ".rmvb" or ".mpg" or ".mpeg" or ".avi" => 2,
        ".pdf" or ".wav" or ".mp3" or ".aac" or ".midi" or ".wma" or ".rm" => 3,
        ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".wps" or ".tif" or ".tiff" => 4,
        _ => 5
    };
}
