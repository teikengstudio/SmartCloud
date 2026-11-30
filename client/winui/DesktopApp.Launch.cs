using SmartCloud.Client;

namespace SmartCloud.Desktop;

public sealed partial class DesktopApp
{
    private readonly LessonIpc lessonIpc = new();
    private readonly SemaphoreSlim lessonLookup = new(1);
    private long quickLaunchVersion;
    private QuickLessonWindow? quickWindow;
    private Guid quickAccount;
    private string? lastKnownSubject;
    private bool quickShownForSubject;
    private LessonSlot? signInPromptSlot;
    internal LessonSlot? CurrentLesson { get; private set; }
    internal string? CurrentSubject => CurrentLesson?.Subject;
    internal event Action? SubjectChanged;

    private void DispatchLaunch(DesktopLaunch request)
    {
        if (quitting) return;
        if (request is { Error: null, QuickLesson: true, Update: null, Path: null, RestoreAccount: null })
        {
            _ = OpenQuickFromCommandAsync(request.Account);
            return;
        }
        if (request is { Error: null, Update: null, Path: null, Account: null, RestoreAccount: null })
        {
            if (request.Silent) { silentResident = true; UpdateTray(); return; }
            OpenWindow();
            return;
        }
        OpenBrowser(launch: request);
    }

    private async Task MonitorLessonAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // ClassIsland broadcasts time-state transitions, not in-slot subject changes.
                await RefreshLessonAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task<LessonSlot?> RefreshLessonAsync(CancellationToken ct)
    {
        try
        {
            // Finish and publish an older lookup before starting a command's fresh lookup.
            await lessonLookup.WaitAsync(ct);
            try
            {
                var lesson = await lessonIpc.GetLessonAsync(ct);
                if (quitting || ct.IsCancellationRequested) return null;
                ApplyLesson(lesson);
                return CurrentLesson;
            }
            finally { lessonLookup.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    private void ApplyLesson(LessonSlot? lesson)
    {
        if (quitting || lesson == CurrentLesson) return;
        CurrentLesson = lesson;
        if (lesson is not null && lesson != signInPromptSlot) signInPromptSlot = null;
        if (lesson is not null && !StringComparer.Ordinal.Equals(lastKnownSubject, lesson.Subject))
        {
            lastKnownSubject = lesson.Subject;
            quickShownForSubject = false;
        }
        SubjectChanged?.Invoke();
    }

    internal static bool IgnoreLesson(string subject) => subject is "自习" or "早读" or "活动" or "劳动" or "班团课";

    internal bool ShowMissingLessonOnce(LessonSlot slot)
    {
        if (!slot.IsInClass || slot == signInPromptSlot || IgnoreLesson(slot.Subject)) return false;
        signInPromptSlot = slot;
        return true;
    }

    internal CloudAccount? FindCurrentAccount(SmartCloudConnection? connection)
    {
        if (connection is null || CurrentSubject is not { } subject || IgnoreLesson(subject)) return null;
        var accounts = connection.Catalog.Accounts;
        var id = LessonIpc.Match(subject, accounts.Select(account => (account.Id, account.Subject)));
        return accounts.FirstOrDefault(account => account.Id == id);
    }

    private async Task OpenQuickFromCommandAsync(string? alias)
    {
        if (stop is not { } lifetime || quitting) return;
        var version = ++quickLaunchVersion;
        if (alias is null) await RefreshLessonAsync(lifetime.Token);
        if (quitting || version != quickLaunchVersion) return;
        var connection = SmartCloudWorkspace.Shared.Connection;
        var account = alias is null ? FindCurrentAccount(connection) : connection is null ? null :
            SmartCloudBrowser.MatchSavedAlias(connection, alias) is [var matched] ? matched : null;
        string? subject = alias is null ? CurrentSubject : account?.Subject;
        if (connection is not null && account is not null && !string.IsNullOrWhiteSpace(subject))
            OpenQuickLesson(connection, account, subject);
        else
            OpenBrowser(launch: alias is { } named && account is null ? new(Account: named) :
                new(Error: "没有可用于快速上课的科目账户。"));
    }

    internal async Task MaybeShowQuickLessonAsync(SmartCloudConnection connection, CloudFolder folder, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !connection.Drives(folder.AccountId).Any(drive => drive.DiskId == folder.DiskId && drive.IsPersonal)) return;
        var version = quickLaunchVersion;
        var lesson = await RefreshLessonAsync(ct);
        if (ct.IsCancellationRequested || version != quickLaunchVersion || quickShownForSubject || lesson is null ||
            !ReferenceEquals(lesson, CurrentLesson) || connection != SmartCloudWorkspace.Shared.Connection ||
            FindCurrentAccount(connection) is not { } account || account.Id != folder.AccountId) return;
        OpenQuickLesson(connection, account, lesson.Subject);
    }

    private void OpenQuickLesson(SmartCloudConnection connection, CloudAccount account, string subject)
    {
        if (quitting || DesktopPreferences.Shared.Current.HiddenSubjects.Contains(subject, StringComparer.Ordinal)) return;
        if (subject == CurrentSubject) quickShownForSubject = true;
        if (quickWindow is { } existing && quickAccount == account.Id)
        {
            if (hiddenWindow == existing)
            {
                hiddenWindow = null;
                existing.AppWindow.Show();
            }
            existing.Activate();
            return;
        }
        var previous = quickWindow;
        var window = new QuickLessonWindow(subject, account, (file, progress) => OpenLessonFileAsync(connection, file, progress),
            () => OpenPersonalDrive(account.Id), CloseWindow);
        quickWindow = window;
        quickAccount = account.Id;
        TrackWindow(window, () => { if (ReferenceEquals(quickWindow, window)) quickWindow = null; });
        window.Activate();
        if (previous is not null) CloseWindow(previous);
        if (stop is { } lifetime && LessonFiles.Latest(account.Id).Count == 0)
            _ = WarmQuickLessonAsync(connection, account, lifetime.Token);
    }

    private async Task OpenLessonFileAsync(SmartCloudConnection connection, LessonFile file,
        IProgress<(long Received, long? Total)> progress)
    {
        if (quitting || stop is not { } lifetime || connection != SmartCloudWorkspace.Shared.Connection) return;
        var token = lifetime.Token;
        try
        {
            await connection.RunAsync(ct => SmartCloudBrowser.OpenPreviewFileAsync(connection, file.Folder, file.Trail,
                file.Entry, ct, progress), token);
            if (!token.IsCancellationRequested && connection == SmartCloudWorkspace.Shared.Connection)
                SmartCloudBrowser.NoteRecent(connection, file.Folder, file.Trail, file.Entry);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || connection != SmartCloudWorkspace.Shared.Connection) { }
        catch (Exception ex)
        {
            connection.Record("Preview file", ex);
            throw;
        }
        finally { connection.NotifyDataChanged(); }
    }

    private void OpenPersonalDrive(Guid accountId)
    {
        if (quitting) return;
        if (SmartCloudWorkspace.Shared.Connection is { } connection &&
            connection.Drives(accountId).FirstOrDefault(drive => drive.IsPersonal) is { } drive)
        {
            foreach (var window in windows.Keys)
            {
                if (window.Content is not SmartCloudBrowser browser || !browser.IsInDrive(connection, accountId, drive.DiskId)) continue;
                if (hiddenWindow == window)
                {
                    hiddenWindow = null;
                    window.AppWindow.Show();
                }
                else if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
                    presenter.Restore();
                window.Activate();
                return;
            }
        }
        OpenBrowser(launch: new(RestoreAccount: accountId));
    }

    private static async Task WarmQuickLessonAsync(SmartCloudConnection connection, CloudAccount account, CancellationToken ct)
    {
        try
        {
            var drives = connection.Drives(account.Id);
            if (drives.Length == 0)
                await connection.RunAsync(async token => drives = await connection.ReadDrivesAsync(account.Id, token).ConfigureAwait(false), ct);
            if (drives.FirstOrDefault(drive => drive.IsPersonal) is { } drive)
                await LessonFiles.ScanAsync(connection, account, new(account.Id, drive.DiskId, 0), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { connection.Record("Quick lesson scan", ex); }
    }
}
