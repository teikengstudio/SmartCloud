using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartCloud.Protocol;

namespace SmartCloud.Probe;

internal static class Program
{
    private const int MaxInputBytes = 8192;
    private const string SearchNonce = "SCProbe9d74a38f2c78437fbf14eac1457b4ba0";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions InputJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--report" || !Path.IsPathFullyQualified(args[1]))
            return 2;
        string reportPath = args[1];

        // Leave a second of the overall deadline for emitting a timeout report.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        using var work = new CancellationTokenSource(TimeSpan.FromSeconds(54));
        CancellationToken ct = work.Token;
        var steps = new List<Step>();
        bool passed = false;
        try
        {
            var (input, endpoint) = await Run("Input", () => Task.Run(ReadInput, ct));
            using var session = await Run("Login", () => SmartCloudSession.LoginAsync(
                endpoint, input.LoginName, input.Password, input.AllowLegacyHttp, ct, Wire));
            await Run("ListDisks", () => session.ListDisksAsync(ct));
            await Run("ListChildFolders", () => session.ListChildFoldersAsync(input.DiskId, input.ParentId, ct));
            await Run("ListFiles", () => session.ListFilesAsync(input.DiskId, input.ParentId, pageSize: 1, cancellationToken: ct));
            await Run("KeywordSearch", () => session.SearchAsync(input.DiskId, input.ParentId, "", SearchNonce, "filename", 0, 1, ct));
            await Run("GetServerTime", () => session.GetServerTimeAsync(ct));
            await Run("GetAccountDetails", () => session.GetAccountDetailsAsync(input.Password, ct));
            passed = true;
        }
        catch (Exception)
        {
            // Run records the sanitized error, never exception text or response data.
        }

        Step[] snapshot;
        lock (steps)
            snapshot = steps.ToArray();
        try
        {
            await Task.Run(() =>
            {
                using var report = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(report, new { Outcome = passed ? "passed" : "failed", Steps = snapshot });
            }, deadline.Token).WaitAsync(deadline.Token);
            return passed ? 0 : 2;
        }
        catch (Exception)
        {
            return 2;
        }

        async Task<T> Run<T>(string operation, Func<Task<T>> action)
        {
            long started = Stopwatch.GetTimestamp();
            string? error = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                return await action().WaitAsync(ct);
            }
            catch (Exception ex)
            {
                error = ex switch
                {
                    InputException invalid => invalid.Code,
                    OperationCanceledException when ct.IsCancellationRequested => "Timeout",
                    _ => ex.GetType().Name
                };
                throw;
            }
            finally
            {
                lock (steps)
                {
                    int? statusCode = steps.Count > 0 && steps[^1].Kind == "wire" ? steps[^1].StatusCode : null;
                    steps.Add(new("operation", operation, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        error is null ? "passed" : "failed", statusCode, error));
                }
            }
        }

        void Wire(SmartCloudDiagnostic entry)
        {
            // Only known protocol modules and diagnostic labels are reportable.
            string operation = entry.Operation is "0000" or "0001" or "2001" or "1001" or "2002" or "4006" or "3013" or "1005" or "2006"
                ? entry.Operation : "unknown";
            string status = entry.Phase switch { "completed" => "passed", "failed" => "failed", _ => "unknown" };
            string? error = entry.ErrorType switch
            {
                null => null,
                "HttpRequestException" or "TaskCanceledException" or "OperationCanceledException" or "InvalidDataException" or
                    "SmartCloudProtocolException" or "IOException" or "OverflowException" => entry.ErrorType,
                _ => "OtherError"
            };
            lock (steps)
                steps.Add(new("wire", operation, entry.ElapsedMilliseconds, status, entry.StatusCode, error));
        }
    }

    private static (Input Input, Uri Endpoint) ReadInput()
    {
        if (!Console.IsInputRedirected)
            throw new InputException("RedirectedInputRequired");

        // An inherited Windows pipe can block synchronously. The caller waits on this worker with a deadline.
        using var stream = Console.OpenStandardInput();
        byte[] buffer = new byte[MaxInputBytes + 2];
        int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                int read = stream.Read(buffer.AsSpan(length));
                if (read == 0)
                    break;
                int newline = buffer.AsSpan(length, read).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    length += newline;
                    if (length > 0 && buffer[length - 1] == '\r')
                        length--;
                    break;
                }
                length += read;
            }

            ReadOnlySpan<byte> line = buffer.AsSpan(0, length);
            if (length is 0 or > MaxInputBytes || line.IndexOf((byte)'\r') >= 0)
                throw new InputException("InvalidInputLine");
            _ = Utf8.GetCharCount(line);
            Input input = JsonSerializer.Deserialize<Input>(line, InputJson) ?? throw new InputException("InvalidInput");

            if (string.IsNullOrWhiteSpace(input.ExpectedComputer) ||
                !string.Equals(input.ExpectedComputer, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                throw new InputException("ComputerMismatch");
            if (input.WriteSample)
                throw new InputException("WriteSampleNotSupported");
            if (string.IsNullOrWhiteSpace(input.LoginName) || string.IsNullOrEmpty(input.Password))
                throw new InputException("CredentialsRequired");
            if (input.DiskId <= 0 || input.ParentId < 0)
                throw new InputException("InvalidBrowseScope");

            string text = input.Endpoint;
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? endpoint) || !endpoint.IsWellFormedOriginalString() ||
                (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) || endpoint.Host.Length == 0 ||
                endpoint.UserInfo.Length != 0 || text.AsSpan().IndexOfAny('?', '#') >= 0 ||
                !text.EndsWith("/clientAPI.do", StringComparison.Ordinal) || !endpoint.AbsolutePath.EndsWith("/clientAPI.do", StringComparison.Ordinal))
                throw new InputException("InvalidEndpoint");
            int authority = text.IndexOf("://", StringComparison.Ordinal) + 3;
            if (text.AsSpan(authority, text.IndexOf('/', authority) - authority).IndexOf('@') >= 0)
                throw new InputException("InvalidEndpoint");
            if (endpoint.Scheme == Uri.UriSchemeHttp && !input.AllowLegacyHttp)
                throw new InputException("LegacyHttpNotAllowed");
            return (input, endpoint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private sealed record Input(string Endpoint, string LoginName, string Password, string ExpectedComputer,
        long DiskId, long ParentId, bool AllowLegacyHttp, bool AllowPlainFtp, bool WriteSample);

    private sealed record Step(string Kind, string Operation, long ElapsedMilliseconds, string Status, int? StatusCode, string? ErrorType);

    private sealed class InputException(string code) : Exception
    {
        public string Code { get; } = code;
    }
}
