// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using SmartCloud.Client;

namespace SmartCloud.Desktop
{
    internal sealed class SmartCloudWorkspace
    {
        private sealed record Settings(string? Endpoint, bool AllowLegacyHttp, bool KeepReady, bool AllowPlainFtp, QuickToolbarCommand ToolbarCommands = DefaultToolbar);
        private const QuickToolbarCommand DefaultToolbar = QuickToolbarCommand.Properties | QuickToolbarCommand.NewFolder;
        private static readonly JsonSerializerOptions SettingsJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private static readonly Lazy<SmartCloudWorkspace> Instance = new(() => new());
        private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Initialize the workspace on the UI thread.");
        private volatile bool _allowPlainFtp;

        internal static SmartCloudWorkspace Shared => Instance.Value;
        internal bool KeepReady { get; private set; }
        internal bool AllowPlainFtp => _allowPlainFtp;
        internal SmartCloudConnection? Connection { get; private set; }
        internal bool SettingsReadFailed { get; private set; }
        internal int SettingsVersion { get; private set; }
        internal QuickToolbarCommand ToolbarCommands { get; private set; } = DefaultToolbar;
        internal event Action? ToolbarChanged;
        internal event Action? ConnectionChanged;
        internal event Action? SettingsChanged;

        private SmartCloudWorkspace()
        {
            try
            {
                Settings settings;
                try
                {
                    using var file = File.Open(SettingsPath(), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    settings = JsonSerializer.Deserialize<Settings>(file, SettingsJson) ?? throw new JsonException("Expected a settings object.");
                }
                catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return;
                }

                if (settings.Endpoint is { } text)
                {
                    if (!TryEndpoint(text, settings.AllowLegacyHttp, out var endpoint))
                        throw new JsonException("Invalid configured endpoint.");
                    Connection = new(endpoint, settings.AllowLegacyHttp);
                    _allowPlainFtp = settings.AllowPlainFtp;
                }
                KeepReady = settings.KeepReady;
                ToolbarCommands = settings.ToolbarCommands;
                Connection?.Start();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                SettingsReadFailed = true;
            }
        }

        internal static bool TryEndpoint(string text, bool allowLegacyHttp, [NotNullWhen(true)] out Uri? endpoint)
        {
            endpoint = null;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            text = text.Trim();
            if (text.AsSpan().ContainsAny('?', '#', '\\') ||
                !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() || uri.Host.Length == 0 ||
                (uri.Scheme != Uri.UriSchemeHttps && !(allowLegacyHttp && uri.Scheme == Uri.UriSchemeHttp)))
                return false;

            // Reject even an empty userinfo marker, which Uri.UserInfo reports as an empty string.
            var authority = text.AsSpan(uri.Scheme.Length + 3);
            int slash = authority.IndexOf('/');
            if ((slash < 0 ? authority : authority[..slash]).Contains('@'))
                return false;

            endpoint = uri;
            return true;
        }

        internal void SetKeepReady(bool value) => Apply(Connection?.Endpoint, Connection?.AllowLegacyHttp == true, value, AllowPlainFtp);

        internal void Stop() => Connection?.Stop();

        internal void SetToolbarCommands(QuickToolbarCommand commands)
        {
            if (commands == ToolbarCommands) return;
            if (SettingsReadFailed) throw new IOException("Repair the existing settings before changing toolbar preferences.");
            Save(new(Connection?.Endpoint.AbsoluteUri, Connection?.AllowLegacyHttp == true, KeepReady, AllowPlainFtp, commands));
            ToolbarCommands = commands;
            ToolbarChanged?.Invoke();
        }

        internal void Apply(Uri? endpoint, bool allowLegacyHttp, bool keepReady, bool allowPlainFtp)
        {
            if (!_dispatcher.HasThreadAccess)
                throw new InvalidOperationException("Update settings on the UI thread.");
            if (endpoint is not null && !TryEndpoint(endpoint.OriginalString, allowLegacyHttp, out endpoint))
                throw new ArgumentException("Use an absolute HTTPS endpoint or explicitly allow legacy HTTP. Do not include credentials, a query or a fragment.", nameof(endpoint));

            allowLegacyHttp &= endpoint is not null;
            allowPlainFtp &= endpoint is not null;
            var previous = Connection;
            bool same = previous is null ? endpoint is null : previous.Endpoint == endpoint && previous.AllowLegacyHttp == allowLegacyHttp;
            var next = same ? previous : endpoint is null ? null : new SmartCloudConnection(endpoint, allowLegacyHttp);
            try
            {
                Save(new(endpoint?.AbsoluteUri, allowLegacyHttp, keepReady, allowPlainFtp, ToolbarCommands));
            }
            catch
            {
                if (!same)
                    next?.Stop();
                throw;
            }

            bool hadError = SettingsReadFailed;
            bool changed = hadError || !same || KeepReady != keepReady || AllowPlainFtp != allowPlainFtp;
            SettingsReadFailed = false;
            SettingsVersion++;
            KeepReady = keepReady;
            _allowPlainFtp = allowPlainFtp;
            if (!same)
            {
                previous?.Stop();
                Connection = next;
                next?.Start();
            }
            if (!same || hadError)
                ConnectionChanged?.Invoke();
            if (changed)
                SettingsChanged?.Invoke();
        }

        private static string SettingsPath()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0)
                throw new InvalidOperationException("Local application data is unavailable.");
            return Path.Combine(local, "YuWang", "settings.json");
        }

        private static void Save(Settings settings)
        {
            string path = SettingsPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, settings, SettingsJson);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            catch
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    internal sealed class SmartCloudConnection
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _operations = new(1);
        private readonly ConcurrentDictionary<Guid, (CloudDrive[] Drives, long? TotalBytes, bool Stale)> _driveData = new();
        private readonly Queue<string> _diagnostics = new();
        private readonly Lock _diagnosticLock = new();
        private static readonly Lock OperationsLogLock = new();
        private int _stopped;

        internal Uri Endpoint { get; }
        internal bool AllowLegacyHttp { get; }
        internal AccountCatalog Catalog { get; }
        internal CloudContent Content { get; }
        internal event Action? DataChanged;
        internal event Action? DiagnosticsChanged;
        internal event Action? AutomaticRefreshCompleted;

        internal SmartCloudConnection(Uri endpoint, bool allowLegacyHttp)
        {
            Endpoint = endpoint;
            AllowLegacyHttp = allowLegacyHttp;
            Catalog = new(endpoint, allowLegacyHttp);
            Content = new(Catalog);
            // AccountCatalog emits only local milestones and redacted wire metadata.
            Catalog.Diagnostic += message => Record(message);
            Content.Diagnostic += _ => Record("Cache service event");
        }

        internal CloudDrive[] Drives(Guid id) => _driveData.GetValueOrDefault(id).Drives ?? [];

        internal CloudStorageUsage? StorageUsage(Guid id, long diskId)
        {
            if (!_driveData.TryGetValue(id, out var data) || data.Stale)
                return null;
            foreach (var drive in data.Drives)
            {
                if (drive.IsPersonal && drive.DiskId == diskId)
                    return data.TotalBytes.HasValue || drive.UsedBytes.HasValue ? new(data.TotalBytes, drive.UsedBytes) : null;
            }
            return null;
        }

        internal async Task<CloudDrive[]> ReadDrivesAsync(Guid id, CancellationToken ct)
        {
            CloudDrive[] drives;
            try
            {
                drives = await Catalog.GetDrivesAsync(id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Keep already discovered drives navigable, but do not display stale measurements as current.
                if (_driveData.TryGetValue(id, out var previous) &&
                    _driveData.TryUpdate(id, (previous.Drives, null, true), previous))
                    NotifyDataChanged();
                throw;
            }

            long? totalBytes = null;
            if (drives.Any(drive => drive.IsPersonal))
            {
                if (_driveData.TryAdd(id, (drives, null, false)))
                    NotifyDataChanged();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    totalBytes = await Catalog.GetStorageTotalBytesAsync(id, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is (OperationCanceledException or
                    HttpRequestException or IOException or InvalidDataException or JsonException or SmartCloud.Protocol.SmartCloudProtocolException))
                {
                    Record("Read storage quota", ex);
                }
            }
            _driveData[id] = (drives, totalBytes, false);
            NotifyDataChanged();
            return drives;
        }

        internal Task<bool> RefreshDrivesAsync(CancellationToken ct) => RefreshDrivesAsync(ct, warmSavedRoots: false);

        private async Task<bool> RefreshDrivesAsync(CancellationToken ct, bool warmSavedRoots)
        {
            bool success = true;
            foreach (var account in Catalog.Accounts)
            {
                ct.ThrowIfCancellationRequested();
                if (warmSavedRoots && !account.IsSaved)
                    continue;
                CloudDrive[] drives;
                try
                {
                    drives = await ReadDrivesAsync(account.Id, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    Record("Read drives", ex);
                    success = false;
                    continue;
                }
                if (!warmSavedRoots)
                    continue;
                NotifyDataChanged();
                foreach (var drive in drives)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await Content.RefreshAsync(new(account.Id, drive.DiskId, 0), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                    {
                        Record("Background folder refresh", ex);
                        success = false;
                    }
                }
            }
            return success;
        }

        internal void InvalidateDrives(Guid id)
        {
            _driveData.TryRemove(id, out _);
        }

        internal void NotifyDataChanged() => DataChanged?.Invoke();

        internal async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
            await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                await operation(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _operations.Release();
            }
        }

        internal string Diagnostics
        {
            get
            {
                lock (_diagnosticLock)
                    return string.Join(Environment.NewLine, _diagnostics);
            }
        }

        internal void Record(string operation, Exception? ex = null)
        {
            var status = ex is HttpRequestException { StatusCode: { } http } ? $" (HTTP {(int)http})" : string.Empty;
            var error = ex is null ? string.Empty : $": {ex.GetType().Name}{status}";
            lock (_diagnosticLock)
            {
                if (_diagnostics.Count == 24)
                    _diagnostics.Dequeue();
                _diagnostics.Enqueue($"{DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {operation}{error}");
            }
            if (ex is not null) WriteOperationError(operation, error);
            DiagnosticsChanged?.Invoke();
        }

        private static void WriteOperationError(string operation, string error)
        {
            try
            {
                lock (OperationsLogLock)
                {
                    string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YuWang", "Logs");
                    string file = Path.Combine(folder, "operations.log");
                    Directory.CreateDirectory(folder);
                    if (File.Exists(file) && new FileInfo(file).Length >= 256 * 1024)
                        File.Move(file, Path.Combine(folder, "operations.previous.log"), overwrite: true);
                    File.AppendAllText(file, $"{DateTimeOffset.Now:O}  {operation}{error}{Environment.NewLine}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        internal void Start() => _ = Task.Run(WarmLoopAsync);

        internal void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;
            _ = StopAsync();

            async Task StopAsync()
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                await _operations.WaitAsync().ConfigureAwait(false);
                try
                {
                    Catalog.Dispose();
                }
                finally
                {
                    _operations.Release();
                }
            }
        }

        private async Task WarmLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        await RunAsync(ct => RefreshDrivesAsync(ct, warmSavedRoots: true), _stop.Token).ConfigureAwait(false);
                        foreach (var account in Catalog.Accounts.Where(account => account.IsSaved))
                        {
                            if (Drives(account.Id).FirstOrDefault(drive => drive.IsPersonal) is not { } drive) continue;
                            try { await LessonFiles.ScanAsync(this, account, new(account.Id, drive.DiskId, 0), _stop.Token).ConfigureAwait(false); }
                            catch (Exception ex) when (!(ex is OperationCanceledException && _stop.IsCancellationRequested)) { Record("Scan changed folders", ex); }
                        }
                        NotifyDataChanged();
                        AutomaticRefreshCompleted?.Invoke();
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && _stop.IsCancellationRequested))
                    {
                        Record("Background refresh", ex);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(60), _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
        }
    }
}
