using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace SmartCloud.Desktop;

// All route changes and callbacks run on the primary instance's dispatcher.
internal static class DesktopTransferNotifications
{
    private const string TokenKey = "transferToken";
    private static readonly TimeSpan ActionLifetime = TimeSpan.FromMinutes(30);
    private static readonly Dictionary<string, Route> Routes = new(StringComparer.Ordinal);
    private static AppNotificationManager? _manager;
    private static DispatcherQueue? _dispatcher;
    private static DispatcherQueueTimer? _expiryTimer;
    private static string _group = NewId();

    private sealed record Route(DateTimeOffset Expires, string Verb, Action? Invoke);

    internal static void Initialize()
    {
        if (_manager is not null) return;
        try
        {
            if (!AppNotificationManager.IsSupported() || DispatcherQueue.GetForCurrentThread() is not { } dispatcher) return;
            var manager = AppNotificationManager.Default;
            _dispatcher = dispatcher;
            manager.NotificationInvoked += NotificationInvoked;
            try { manager.Register(); }
            catch
            {
                manager.NotificationInvoked -= NotificationInvoked;
                _dispatcher = null;
                throw;
            }
            _manager = manager;
            DesktopPreferences.Shared.Changed += PreferencesChanged;
        }
        catch (Exception ex) { Log(ex); }
    }

    internal static void Dispose()
    {
        if (_manager is not { } manager) return;
        _manager = null;
        _dispatcher = null;
        DesktopPreferences.Shared.Changed -= PreferencesChanged;
        Clear(manager);
        try
        {
            manager.NotificationInvoked -= NotificationInvoked;
            manager.Unregister();
        }
        catch (Exception ex) { Log(ex); }
    }

    private static void PreferencesChanged()
    {
        if (!Enabled && _manager is { } manager) Clear(manager);
    }

    private static bool Enabled => DesktopPreferences.Shared.Current.TransferNotifications;
    internal static bool IsEnabled => _manager is not null && Enabled;
    private static string NewId() => Guid.NewGuid().ToString("N");

    private static void Clear(AppNotificationManager manager)
    {
        Routes.Clear();
        _expiryTimer?.Stop();
        _expiryTimer = null;
        string group = _group;
        _group = NewId();
        _ = RemoveGroupAsync(manager, group);
    }

    private static async Task RemoveGroupAsync(AppNotificationManager manager, string group)
    {
        try { await manager.RemoveByGroupAsync(group).AsTask().ConfigureAwait(false); }
        catch (Exception ex) { Log(ex); }
    }

    private static void NotificationInvoked(AppNotificationManager _, AppNotificationActivatedEventArgs args)
    {
        if (args.Arguments.TryGetValue(TokenKey, out string? token) &&
            args.Arguments.TryGetValue("action", out string? action))
            _dispatcher?.TryEnqueue(() => Activate(token, action));
    }

    private static void Activate(string token, string action)
    {
        if (!IsEnabled || !Routes.TryGetValue(token, out var route) ||
            (action != "dismiss" && action != route.Verb)) return;
        Routes.Remove(token); // Consume the exact progress/terminal notice, never its replacement.
        if (action == route.Verb && route.Expires > DateTimeOffset.UtcNow)
            try { route.Invoke?.Invoke(); }
            catch (Exception ex) { Log(ex); }
    }

    private static void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (token, route) in Routes)
            if (route.Expires <= now) Routes.Remove(token);
        if (Routes.Count == 0) _expiryTimer?.Stop();
    }

    private static void Track(string token, Route route)
    {
        Routes[token] = route;
        if (_expiryTimer is null && _dispatcher is { } dispatcher)
        {
            _expiryTimer = dispatcher.CreateTimer();
            _expiryTimer.Interval = TimeSpan.FromMinutes(1);
            _expiryTimer.Tick += (_, _) => PruneExpired();
        }
        if (_expiryTimer is { IsRunning: false } timer) timer.Start();
    }

    private static void Log(Exception ex) => Trace.TraceWarning("SmartCloud transfer notification: {0}", ex.GetType().Name);

    internal sealed class Transfer
    {
        private string? _tag;
        private string? _groupAtShow;
        private string? _progressToken;
        private long _lastUpdate;
        private bool _updatesStopped;
        private uint _sequence;

        internal void Report(string title, string status, int? percent, string? bytes, Action cancel)
        {
            if (_manager is not { } manager || !Enabled) return;
            if (_groupAtShow != _group)
            {
                _groupAtShow = _group;
                _progressToken = NewId();
                _sequence = 0;
                _updatesStopped = false;
                Show(manager, title, status, "取消", "cancel", cancel, _progressToken, percent, bytes, progress: true);
                _lastUpdate = Environment.TickCount64;
            }
            else if (!_updatesStopped && _progressToken is { } token && Routes.ContainsKey(token) &&
                Environment.TickCount64 - _lastUpdate >= 500)
            {
                _lastUpdate = Environment.TickCount64;
                _ = UpdateAsync(manager, _tag!, _group, token, status, percent, bytes);
            }
        }

        internal void Finish(string title, string status, Action? open)
        {
            if (_progressToken is { } previous) Routes.Remove(previous);
            _progressToken = null;
            if (_manager is { } manager && Enabled)
                Show(manager, title, status, open is null ? null : "打开", "open", open, NewId());
        }

        private void Show(AppNotificationManager manager, string title, string status, string? label, string action,
            Action? invoke, string token, int? percent = null, string? bytes = null, bool progress = false)
        {
            try
            {
                var builder = new AppNotificationBuilder().MuteAudio().AddText(title);
                if (progress)
                    builder.AddProgressBar(new AppNotificationProgressBar().BindValue().BindStatus().BindValueStringOverride());
                else
                    builder.AddText(status);
                if (label is not null) builder.AddButton(Button(label, action, token));
                builder.AddButton(Button("知道了", "dismiss", token));
                var notification = builder.BuildNotification();
                notification.Tag = _tag ??= NewId();
                notification.Group = _group;
                notification.Expiration = DateTimeOffset.UtcNow + (progress ? TimeSpan.FromDays(1) : ActionLifetime);
                notification.ExpiresOnReboot = true;
                if (progress) notification.Progress = ProgressData(status, percent, bytes);
                manager.Show(notification);
                if (notification.Id != 0)
                    Track(token, new(notification.Expiration, action, invoke));
            }
            catch (Exception ex) { Log(ex); }
        }

        private static AppNotificationButton Button(string label, string action, string token) =>
            new AppNotificationButton(label).AddArgument(TokenKey, token).AddArgument("action", action);

        // The SDK's bindable value only accepts a fraction, so show byte text rather than a percent when the total is unknown.
        private AppNotificationProgressData ProgressData(string status, int? percent, string? bytes) => new(++_sequence)
        {
            Status = status,
            Value = (percent ?? 0) / 100d,
            ValueStringOverride = bytes ?? "等待数据",
        };

        private async Task UpdateAsync(AppNotificationManager manager, string tag, string group, string token, string status,
            int? percent, string? bytes)
        {
            try
            {
                if (await manager.UpdateAsync(ProgressData(status, percent, bytes), tag, group).AsTask().ConfigureAwait(false) !=
                    AppNotificationProgressResult.Succeeded)
                    StopUpdates(token);
            }
            catch (Exception ex)
            {
                StopUpdates(token);
                Log(ex);
            }
        }

        private void StopUpdates(string token) => _dispatcher?.TryEnqueue(() =>
        {
            // The shell may already have dismissed the toast while its Cancel activation is in flight.
            if (_progressToken == token) _updatesStopped = true;
        });
    }
}
