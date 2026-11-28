using System.Buffers;
using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace SmartCloud.Protocol;

/// <summary>One authenticated session against the legacy clientAPI.do endpoint.</summary>
public sealed partial class SmartCloudSession : IDisposable
{
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly HttpClient http;
    private readonly Uri endpoint;
    private readonly Action<SmartCloudDiagnostic>? diagnostics;
    private long clockOffset;

    public string LoginName { get; }
    public JsonElement Account { get; private set; }
    public JsonElement ServerInfo { get; private set; }

    private SmartCloudSession(Uri endpoint, string loginName, Action<SmartCloudDiagnostic>? diagnostics)
    {
        this.endpoint = endpoint;
        this.diagnostics = diagnostics;
        LoginName = loginName;
        http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        });
    }

    /// <param name="endpoint">The approved, absolute server root URL or explicit API endpoint, including any deployment path.</param>
    /// <param name="loginName">School platform account name.</param>
    /// <param name="password">The account password. The library does not persist it.</param>
    /// <param name="allowInsecureHttp">Permit legacy HTTP on a trusted network. The legacy cipher does not replace TLS.</param>
    /// <param name="cancellationToken">Cancels connection, handshakes, and login.</param>
    /// <param name="diagnostics">Optional observer receives only operation IDs, timing, status and exception types.</param>
    public static async Task<SmartCloudSession> LoginAsync(Uri endpoint, string loginName, string password,
        bool allowInsecureHttp = false, CancellationToken cancellationToken = default, Action<SmartCloudDiagnostic>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(loginName);
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
            endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.Scheme == Uri.UriSchemeHttp && (endpoint.IsLoopback || allowInsecureHttp)))
            throw new ArgumentException("Use an absolute HTTPS endpoint or explicitly allow legacy HTTP.", nameof(endpoint));

        if (endpoint.AbsolutePath == "/" && endpoint.Query.Length == 0)
            endpoint = new Uri(endpoint, "clientAPI.do");

        var session = new SmartCloudSession(endpoint, loginName, diagnostics);
        try
        {
            JsonElement time = await session.SendCoreAsync("0000", [], cancellationToken).ConfigureAwait(false);
            if (ReadInteger(time) is long serverTime && serverTime > 0)
                session.clockOffset = checked(serverTime - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            else if (time.ValueKind == JsonValueKind.Object && time.TryGetProperty("timestamp", out JsonElement timestamp) &&
                ReadInteger(timestamp) is long nestedTime && nestedTime > 0)
                session.clockOffset = checked(nestedTime - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await session.SendCoreAsync("0001", [], cancellationToken).ConfigureAwait(false);
            session.Account = await session.SendAsync("2001", new { loginname = loginName, password, equip = "PC" }, cancellationToken).ConfigureAwait(false);
            session.ServerInfo = await session.SendAsync("1001", null, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>Lists storage categories and their disks (legacy module 2002).</summary>
    public Task<JsonElement> ListDisksAsync(CancellationToken cancellationToken = default) =>
        SendAsync("2002", new { loginname = LoginName }, cancellationToken);

    public Task<JsonElement> GetAccountDetailsAsync(string password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return SendAsync("2006", new { loginname = LoginName, password }, cancellationToken);
    }

    public Task<JsonElement> GetServerTimeAsync(CancellationToken cancellationToken = default) =>
        SendAsync("1005", null, cancellationToken);

    public Task<JsonElement> ListFilesAsync(long diskId, long folderId, int page = 0, int pageSize = 100,
        CancellationToken cancellationToken = default) => SearchAsync(diskId, folderId, "", "", "filename", page, pageSize, cancellationToken);

    public async Task<JsonElement> GetFileInfoAsync(long fileId, CancellationToken cancellationToken = default)
    {
        JsonElement data = await SendAsync("3007", new { fileid = FormatFileCommandId(fileId, nameof(fileId)) }, cancellationToken).ConfigureAwait(false);
        data = ReadStructuredData("3007", data);
        if (data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("SmartCloud file metadata must be an object.");
        return data;
    }

    public Task<JsonElement> CheckContentExistsAsync(string md5, CancellationToken cancellationToken = default) =>
        SendAsync("3001", new { md5 = NormalizeMd5(md5) }, cancellationToken);

    private static string NormalizeMd5(string md5)
    {
        ArgumentNullException.ThrowIfNull(md5);
        if (md5.Length != 32 || !md5.All(Uri.IsHexDigit))
            throw new ArgumentException("Use a 32-digit hexadecimal MD5 value.", nameof(md5));
        return md5.ToLowerInvariant();
    }

    /// <summary>Resolves file metadata and streams its content to the caller-owned destination.</summary>
    public async Task DownloadFileAsync(long fileId, Stream destination, CancellationToken cancellationToken = default)
    {
        JsonElement file = await GetFileInfoAsync(fileId, cancellationToken).ConfigureAwait(false);
        if (!file.TryGetProperty("fileurl", out JsonElement value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: > 0 } fileUrl || !Uri.TryCreate(fileUrl, UriKind.RelativeOrAbsolute, out Uri? target))
            throw new InvalidDataException("SmartCloud file metadata did not contain a valid download URL.");
        await DownloadAsync(target, destination, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Streams a file from a server-returned file URL on the endpoint's origin. The destination remains open.</summary>
    /// <remarks>
    /// Progress starts at zero after successful response headers and counts successful writes, not file validation.
    /// A positive expected length takes precedence over a positive Content-Length; otherwise the total is unknown.
    /// </remarks>
    public async Task DownloadAsync(Uri fileUrl, Stream destination, CancellationToken cancellationToken = default,
        IProgress<(long Received, long? Total)>? progress = null, long? expectedLength = null)
    {
        ArgumentNullException.ThrowIfNull(fileUrl);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("The destination must be writable.", nameof(destination));
        Uri target = new(endpoint, fileUrl);
        if (target.Scheme != endpoint.Scheme || target.IdnHost != endpoint.IdnHost || target.Port != endpoint.Port ||
            target.UserInfo.Length != 0 || target.Fragment.Length != 0)
            throw new ArgumentException("The download URL must be on the approved server origin.", nameof(fileUrl));

        long started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            status = (int)response.StatusCode;
            response.EnsureSuccessStatusCode();
            if (progress is null)
                await response.Content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            else
            {
                long? total = expectedLength is > 0 ? expectedLength : response.Content.Headers.ContentLength;
                await CopyWithProgressAsync(response.Content, destination, progress, total is > 0 ? total : null, cancellationToken)
                    .ConfigureAwait(false);
            }
            Report("download", "completed", started, status);
        }
        catch (Exception ex)
        {
            Report("download", "failed", started, status, ex);
            throw;
        }
    }

    private static async Task CopyWithProgressAsync(HttpContent content, Stream destination,
        IProgress<(long Received, long? Total)> progress, long? total, CancellationToken ct)
    {
        ReportProgress(0);
        Stream source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long received = 0, reported = 0;
        long interval = Stopwatch.Frequency / 10;
        long nextReport = Stopwatch.GetTimestamp() + interval;
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) != 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                received += count;
                long now = Stopwatch.GetTimestamp();
                if (now < nextReport) continue;
                reported = received;
                ReportProgress(reported);
                nextReport = now + interval;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Flush the last actual count even if the HTTP body ended prematurely.
            if (received != reported && !ct.IsCancellationRequested) ReportProgress(received);
        }

        void ReportProgress(long count)
        {
            try { progress.Report((count, total)); }
            catch (Exception ex) { Trace.TraceError("SmartCloud download progress observer failed: {0}", ex.GetType().Name); }
        }
    }

    private Task<JsonElement> SendAsync(string moduleId, object? parameters, CancellationToken cancellationToken) =>
        SendCoreAsync(moduleId, JsonSerializer.SerializeToUtf8Bytes(parameters, WireJson), cancellationToken);

    private async Task<JsonElement> SendCoreAsync(string moduleId, byte[] parameters, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            string timestamp = checked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + clockOffset).ToString(CultureInfo.InvariantCulture);
            using var form = new FormUrlEncodedContent(LegacyPacket.Encode(moduleId, timestamp, parameters));
            using var response = await http.PostAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
            status = (int)response.StatusCode;
            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var result = LegacyPacket.DecodeResponse(moduleId, body);
            Report(moduleId, "completed", started, status);
            return result;
        }
        catch (Exception ex)
        {
            Report(moduleId, "failed", started, status, ex);
            throw;
        }
    }

    private void Report(string operation, string phase, long started, int? status = null, Exception? error = null)
    {
        try
        {
            diagnostics?.Invoke(new(operation, phase, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, status, error?.GetType().Name));
        }
        catch (Exception observerError)
        {
            // An observer failure must not turn an already-completed mutation into an apparent failure.
            Trace.TraceError("SmartCloud diagnostics observer failed: {0}", observerError.GetType().Name);
        }
    }

    private static JsonElement ReadStructuredData(string moduleId, JsonElement data, bool emptyList = false)
    {
        if (data.ValueKind != JsonValueKind.String)
            return data;

        string text = data.GetString()!;
        if (text == "failure")
            throw new SmartCloudProtocolException(moduleId);
        if (emptyList && text.Length == 0)
            return JsonSerializer.SerializeToElement(Array.Empty<JsonElement>());

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid structured data for SmartCloud module {moduleId}.", ex);
        }
    }

    internal static long? ReadInteger(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out long number) => number,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) => number,
        _ => null,
    };

    public void Dispose() => http.Dispose();
}

internal static class LegacyPacket
{
    // Fixed compatibility parameters from the shipped desktop codec. Not credentials or a transport security mechanism.
    private static ReadOnlySpan<byte> Iv => "6666666666666666"u8;

    internal static KeyValuePair<string, string>[] Encode(string moduleId, string timestamp, byte[] parameters)
    {
        using var aes = CreateCipher();
        string payload = Convert.ToHexStringLower(aes.EncryptCbc(parameters, Iv, PaddingMode.PKCS7));
        string sign = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes(timestamp + moduleId + payload)));
        return [new("moduleid", moduleId), new("timestamp", timestamp), new("params", payload), new("sign", sign)];
    }

    internal static JsonElement DecodeResponse(string moduleId, string body)
    {
        try
        {
            using var aes = CreateCipher();
            byte[] encoded = Convert.FromHexString(body.Replace("\r", "").Replace("\n", "").Trim());
            using JsonDocument document = JsonDocument.Parse(aes.DecryptCbc(encoded, Iv, PaddingMode.PKCS7));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out JsonElement field) ||
                SmartCloudSession.ReadInteger(field) is not long result)
                throw new InvalidDataException($"Invalid response envelope for SmartCloud module {moduleId}.");
            if (result == 0)
                throw new SmartCloudProtocolException(moduleId);
            return root.TryGetProperty("data", out JsonElement data) ? data.Clone() : default;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
        {
            throw new InvalidDataException($"Cannot decode response for SmartCloud module {moduleId}.", ex);
        }
    }

    private static Aes CreateCipher()
    {
        Aes aes = Aes.Create();
        aes.Key = "8888888888888888"u8.ToArray();
        return aes;
    }
}

public sealed class SmartCloudProtocolException(string moduleId)
    : Exception($"The SmartCloud server rejected module {moduleId}.")
{
    public string ModuleId { get; } = moduleId;
}

public sealed record SmartCloudDiagnostic(string Operation, string Phase, long ElapsedMilliseconds, int? StatusCode, string? ErrorType);
