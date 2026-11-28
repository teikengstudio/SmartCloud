using System.Text;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.IPC;
using ClassIsland.Shared.IPC.Abstractions.Services;
using ClassIsland.Shared.Models.Profile;
using dotnetCampus.Ipc.IpcRouteds.DirectRouteds;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;
using dotnetCampus.Ipc.Context;
using dotnetCampus.Ipc.Pipes;
using dotnetCampus.Ipc.Pipes.PipeConnectors;

namespace SmartCloud.Client;

public sealed record LessonSlot(string Subject, bool IsInClass, TimeSpan StartTime, TimeSpan EndTime);

public sealed class LessonIpc : IDisposable
{
    private const int LookupTimeoutMs = 1500;
    private const int IpcStepTimeoutMs = 400;
    private readonly object connectionLock = new();
    private IpcProvider? provider;
    private PeerProxy? peer;
    private int peerBroken;
    private IPublicLessonsService? service;
    private bool disposed;

    /// <summary>Reads the current class or the next class during a break; returns null if unavailable or cancelled.</summary>
    public async Task<string?> GetSubjectAsync(CancellationToken ct) =>
        (await GetLessonAsync(ct).ConfigureAwait(false))?.Subject;

    public async Task<LessonSlot?> GetLessonAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(LookupTimeoutMs);
        var token = deadline.Token;
        try
        {
            var lesson = await Task.Run(() => ReadLessonAsync(token), token).WaitAsync(token).ConfigureAwait(false);
            return token.IsCancellationRequested ? null : lesson;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Returns the sole exact match, or null to leave the caller at This PC.</summary>
    public static Guid? Match(string? subject, IEnumerable<(Guid Id, string? Subject)> accounts)
    {
        var key = NormalizeSubject(subject);
        if (key is null)
            return null;

        Guid? match = null;
        foreach (var account in accounts)
        {
            if (!string.Equals(key, NormalizeSubject(account.Subject), StringComparison.Ordinal))
                continue;
            if (match.HasValue)
                return null;
            match = account.Id;
        }
        return match;
    }

    private async Task<LessonSlot?> ReadLessonAsync(CancellationToken ct)
    {
        IpcProvider? activeProvider = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            IPublicLessonsService? lessons;
            lock (connectionLock)
            {
                if (disposed) return null;
                if (Volatile.Read(ref peerBroken) != 0) ResetConnection();
                if (provider is null)
                {
                    provider = new IpcProvider(Guid.NewGuid().ToString("N"), new IpcConfiguration
                    {
                        IpcClientPipeConnector = new IpcClientPipeConnector(static _ => false, TimeSpan.FromMilliseconds(IpcStepTimeoutMs))
                    });
                    var routes = new JsonIpcDirectRoutedProvider(provider);
                    provider.StartServer();
                    routes.StartServer();
                }
                activeProvider = provider;
                lessons = service;
            }

            if (lessons is null)
            {
                // Don't run synchronous IPC getters inline on the handshake thread.
                var connected = await activeProvider.GetAndConnectToPeerAsync(IpcClient.PipeName).WaitAsync(ct)
                    .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                lock (connectionLock)
                {
                    if (disposed || provider != activeProvider) return null;
                    peer = connected;
                    connected.PeerConnectionBroken += (_, _) => Volatile.Write(ref peerBroken, 1);
                    lessons = service = activeProvider.CreateIpcProxy<IPublicLessonsService>(connected,
                        new IpcProxyConfigs { Timeout = IpcStepTimeoutMs });
                }
            }

            // ClassIsland publishes the fields separately. Reject a sample that crosses a slot change.
            var sample = ReadSnapshot(lessons, ct);
            return sample is { } current && sample == ReadSnapshot(lessons, ct)
                ? new(current.Subject, current.State == TimeState.OnClass, current.Start, current.End)
                : null;
        }
        catch (Exception)
        {
            lock (connectionLock)
                if (activeProvider == provider && (peer is null || Volatile.Read(ref peerBroken) != 0)) ResetConnection();
            return null;
        }
    }

    private void ResetConnection()
    {
        provider?.Dispose();
        provider = null;
        peer = null;
        Volatile.Write(ref peerBroken, 0);
        service = null;
    }

    public void Dispose()
    {
        lock (connectionLock)
        {
            disposed = true;
            ResetConnection();
        }
    }

    private static (string Subject, TimeState State, TimeSpan Start, TimeSpan End)? ReadSnapshot(IPublicLessonsService lessons, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!lessons.IsTimerRunning || !lessons.IsClassPlanEnabled || !lessons.IsClassPlanLoaded || !lessons.IsLessonConfirmed)
            return null;

        var state = lessons.CurrentState;
        var active = lessons.CurrentTimeLayoutItem;
        var item = state switch
        {
            TimeState.OnClass when active is { TimeType: 0 } => active,
            TimeState.Breaking when active is { TimeType: 1 } => lessons.NextClassTimeLayoutItem,
            _ => null,
        };
        if (item is not { TimeType: 0 } || item.StartTime >= item.EndTime)
            return null;

        ct.ThrowIfCancellationRequested();
        var subject = state == TimeState.OnClass ? lessons.CurrentSubject : lessons.NextClassSubject;
        return NormalizeSubject(subject?.Name) is { } name ? (name, state, item.StartTime, item.EndTime) : null;
    }

    private static string? NormalizeSubject(string? subject)
    {
        var trimmed = subject?.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, Subject.Fallback.Name, StringComparison.Ordinal))
            return null;

        try
        {
            return trimmed.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return null; // Invalid UTF-16 is not a subject binding.
        }
    }
}
