using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using SmartCloud.Protocol;

namespace SmartCloud.Demo;

internal sealed partial class DemoForm
{
    private static readonly object LogLock = new();
    private readonly AsyncLocal<Guid> correlation = new();
    private Guid activeId;

    private async Task RunAsync(string command, Func<CancellationToken, Task> run)
    {
        if (active is not null) return;
        using var cts = new CancellationTokenSource();
        active = cts;
        correlation.Value = activeId = Guid.NewGuid();
        note = null;
        RefreshButtons();
        status.Text = $"{command} — running…";
        var timer = Stopwatch.StartNew();
        WriteLog(new(DateTimeOffset.UtcNow, activeId, "ui", command, "started", "running", 0, null, null, null));
        string outcome = "ok";
        Exception? error = null;
        try { await run(cts.Token); }
        catch (Exception ex)
        {
            error = ex;
            outcome = ex is OperationCanceledException && (ex is not TaskCanceledException || cts.IsCancellationRequested) ? "cancelled" : "error";
            note ??= ex switch
            {
                InputError invalid => invalid.Hint,
                _ when outcome == "cancelled" => "Operation cancelled.",
                SmartCloudProtocolException => "The server rejected the operation. See Diagnostics.",
                HttpRequestException => "The server request failed. See Diagnostics.",
                _ => "See Diagnostics for the error type and method names."
            };
        }
        finally
        {
            long elapsed = timer.ElapsedMilliseconds;
            RecordUi(command, elapsed, outcome, error);
            status.Text = $"{command} — {outcome} ({elapsed} ms){(note is null ? "" : $". {note}")}";
            active = null;
            activeId = Guid.Empty;
            correlation.Value = Guid.Empty;
            RefreshButtons();
        }
    }

    private void CancelActive()
    {
        if (active is null || active.IsCancellationRequested) return;
        WriteLog(new(DateTimeOffset.UtcNow, activeId, "ui", "Cancel operation", "requested", "ok", 0, null, null, null));
        active.Cancel();
    }

    private void RecordUi(string command, long elapsed, string status, Exception? exception = null)
    {
        string[]? methods = exception is null ? null : new StackTrace(exception, fNeedFileInfo: false).GetFrames()
            .Select(frame =>
            {
                var method = frame.GetMethod();
                string? generated = method?.DeclaringType?.Name;
                int end = generated?.IndexOf('>') ?? -1;
                return end > 1 && method?.Name == "MoveNext" && generated![0] == '<' ? generated[1..end] : method?.Name;
            }).OfType<string>().ToArray();
        int? code = exception is HttpRequestException { StatusCode: { } httpStatus } ? (int)httpStatus : null;
        WriteLog(new(DateTimeOffset.UtcNow, correlation.Value, "ui", command, "completed", status, elapsed, code, exception?.GetType().Name, methods));
    }

    private void Wire(SmartCloudDiagnostic diagnostic)
    {
        // No response/header text or arbitrary diagnostic strings enter the log.
        string command = diagnostic.Operation switch
        {
            { Length: 4 } id when id.All(char.IsAsciiDigit) => id,
            "download" or "ftp.stage" => diagnostic.Operation,
            _ => "unknown"
        };
        string phase = diagnostic.Phase is "started" or "completed" or "failed" or "stored" or "verified" or "existing" ? diagnostic.Phase : "unknown";
        string? type = diagnostic.ErrorType is { Length: > 0 and <= 80 } error && error.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? error : null;
        string outcome = phase == "failed" || diagnostic.ErrorType is not null ? "error" : phase switch
        {
            "started" => "running",
            "unknown" => "unknown",
            _ => "ok"
        };
        WriteLog(new(DateTimeOffset.UtcNow, correlation.Value, "wire", command, phase, outcome, diagnostic.ElapsedMilliseconds, diagnostic.StatusCode, type, null));
    }

    private static string LogPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) throw new DirectoryNotFoundException();
        return Path.Combine(root, "SmartCloud", "logs", "diagnostics.jsonl");
    }

    private void WriteLog(LogEvent entry)
    {
        string line = JsonSerializer.Serialize(entry);
        string? failure = null;
        try
        {
            string path = LogPath();
            lock (LogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
                stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) { failure = ex.GetType().Name; }

        void Display()
        {
            if (IsDisposed) return;
            if (liveLog.TextLength > 150_000) liveLog.Clear();
            liveLog.AppendText(line + Environment.NewLine);
            if (failure is null) return;
            appendError.Text = $"Could not append to saved diagnostics ({failure}). Some entries are available only in the live Diagnostics view.";
            appendError.Visible = true;
        }

        if (InvokeRequired)
        {
            try { BeginInvoke((Action)Display); }
            catch (InvalidOperationException) when (IsDisposed || Disposing) { }
        }
        else Display();
    }

    private async Task ReadLogAsync(CancellationToken ct)
    {
        string text = await Task.Run(() =>
        {
            lock (LogLock)
            {
                using var stream = new FileStream(LogPath(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var recent = new Queue<string>();
                while (reader.ReadLine() is { } line)
                {
                    ct.ThrowIfCancellationRequested();
                    recent.Enqueue(line);
                    if (recent.Count > 500) recent.Dequeue();
                }
                return string.Join(Environment.NewLine, recent);
            }
        }, ct);
        ShowText("Saved diagnostics (latest 500 entries)", text);
    }

    private sealed record LogEvent(DateTimeOffset Utc, Guid Correlation, string Source, string Command, string Phase, string Status,
        long ElapsedMilliseconds, int? StatusCode, string? ErrorType, string[]? StackMethods);

    private static Entry[] Entries(JsonElement data, string kind)
    {
        JsonElement response = Structured(data);
        if (response.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return [];
        if (response.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        IEnumerable<JsonElement> rows = response.EnumerateArray();
        if (kind == "disk") rows = rows.SelectMany(category =>
            Field(category, "disks") is { ValueKind: JsonValueKind.Array } disks ? disks.EnumerateArray() : Enumerable.Empty<JsonElement>());
        string idField = kind + "id", nameField = kind + "name";
        var result = new List<Entry>();
        var seen = new HashSet<long>();
        foreach (JsonElement row in rows)
        {
            if (Integer(Field(row, idField)) is not long id || id <= 0) throw new InvalidDataException();
            if (!seen.Add(id)) continue;
            JsonElement name = Field(row, nameField);
            result.Add(new Entry(id, name.ValueKind == JsonValueKind.String ? name.GetString()! : "", kind == "folder"));
        }
        return result.ToArray();
    }

    private static readonly string[] DetailNumbers = ["fileid", "folderid", "parentid", "diskid", "versionid", "versions", "filesize", "filetype"];
    private static readonly string[] DetailDates = ["createdate", "validdate"];

    private static IEnumerable<List<string>> DetailRows(JsonElement value)
    {
        value = Structured(value);
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
                foreach (var row in DetailRows(item)) yield return row;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var row = new List<string>();
            foreach (string key in DetailNumbers)
                if (Integer(Field(value, key)) is long id) row.Add($"{key}: {id.ToString(CultureInfo.InvariantCulture)}");
            foreach (string key in DetailDates)
            {
                JsonElement date = Field(value, key);
                if (date.ValueKind == JsonValueKind.String && DateTime.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
                    row.Add($"{key}: {parsed:yyyy-MM-dd HH:mm:ss}");
            }
            if (row.Count != 0) yield return row;
        }
    }

    private static JsonElement Structured(JsonElement value)
    {
        RejectFailure(value);
        if (value.ValueKind != JsonValueKind.String) return value;
        string text = value.GetString()!.Trim();
        if (text.Length == 0) return default;
        if (text[0] is not ('{' or '[')) return value;
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static void RejectFailure(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.False || value.ValueKind == JsonValueKind.String &&
            string.Equals(value.GetString()?.Trim(), "failure", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement found) ? found : default;
    private static long? Integer(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out long number) => number,
        JsonValueKind.String => ParseInteger(value.GetString()),
        _ => null
    };
    private static long? ParseInteger(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : null;
}
