using Microsoft.UI.Xaml;
using SmartCloud.Client;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private IReadOnlyList<CloudEntry>? _automaticBaseline;
    private string? _lastSeenSubject;

    private async Task OpenInitialLessonAsync()
    {
        var app = DesktopApp.Instance;
        _lastSeenSubject = app.CurrentSubject;
        if (_connection is not { } connection || _navigation is not { } navigation || !connection.Catalog.Accounts.Any(a => a.IsSaved)) return;
        var token = navigation.Token;
        try
        {
            if (await app.RefreshLessonAsync(token) is { } lesson && !token.IsCancellationRequested &&
                app.FindCurrentAccount(connection) is { IsSaved: true } account)
                await OpenLessonDriveAsync(connection, account, lesson, token, initial: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { connection.Record("Initial navigation", ex); }
    }

    private async Task OpenLessonDriveAsync(SmartCloudConnection connection, CloudAccount account, LessonSlot lesson, CancellationToken ct, bool initial = false)
    {
        var app = DesktopApp.Instance;
        bool IsCurrent(LessonSlot? observed) => !_closed && !ct.IsCancellationRequested && connection == _connection &&
            ReferenceEquals(lesson, observed) && app.FindCurrentAccount(connection)?.Id == account.Id;
        if (!IsCurrent(app.CurrentLesson)) return;
        if (await ResolveRowTrailAsync(new(AccountTitle(account), DriveGlyph, account.Id, null), initial) is { } trail &&
            IsCurrent(await app.RefreshLessonAsync(ct)))
            Navigate(trail);
    }

    private void LessonChanged()
    {
        if (_closed || !_started) return;
        var app = DesktopApp.Instance;
        var subject = app.CurrentSubject;
        RenderDrives();
        DismissNotice("lesson-sign-in");
        if (_lastSeenSubject != subject)
        {
            _lastSeenSubject = subject;
            DismissNotice("lesson-switch");
            if (subject is not null && _connection is { } connection && app.FindCurrentAccount(connection) is { } account &&
                CurrentFolder is { } current && current.AccountId != account.Id)
                Notify(DesktopNoticeKind.Lesson, "科目已切换", $"当前科目为「{subject}」。切换到对应的云盘？", "切换", async () =>
                {
                    if (_closed || _connection != connection || _navigation is not { } navigation ||
                        CurrentFolder is not { } folder || folder.AccountId == account.Id || app.CurrentSubject != subject) return;
                    var token = navigation.Token;
                    if (await app.RefreshLessonAsync(token) is { } lesson && lesson.Subject == subject)
                        await OpenLessonDriveAsync(connection, account, lesson, token);
                }, key: "lesson-switch");
        }
        CheckMissingLessonAccount();
    }

    private void CheckMissingLessonAccount()
    {
        var app = DesktopApp.Instance;
        if (_closed || !_started) return;
        if (_connection is not { } connection || app.CurrentLesson is not { IsInClass: true } slot || app.FindCurrentAccount(connection) is not null)
        {
            DismissNotice("lesson-sign-in");
            return;
        }
        if (!app.ShowMissingLessonOnce(slot)) return;
        Notify(DesktopNoticeKind.SignIn, "请登录科目账户", $"当前科目「{slot.Subject}」未绑定可用的账户。", "登录", async () =>
        {
            if (_closed || _navigation is not { } navigation || !ReferenceEquals(slot, app.CurrentLesson)) return;
            var token = navigation.Token;
            if (ReferenceEquals(slot, await app.RefreshLessonAsync(token)) && !_closed && !token.IsCancellationRequested &&
                connection == _connection && app.FindCurrentAccount(connection) is null)
                await EnrollAsync(defaultSubject: slot.Subject);
        }, TimeSpan.FromSeconds(30), "lesson-sign-in");
    }

    private void AutomaticRefreshCompleted() => DispatcherQueue.TryEnqueue(async () => await RefreshVisibleChangesAsync());

    private async Task RefreshVisibleChangesAsync()
    {
        if (_closed || _connection is not { } connection || CurrentFolder is not { } folder || _navigation is not { } navigation) return;
        DismissNotice("visible-files-changed");
        IReadOnlyList<CloudEntry>? rows = null;
        try
        {
            await connection.RunAsync(async ct => rows = await connection.Content.RefreshAsync(folder, ct).ConfigureAwait(false), navigation.Token);
        }
        catch (OperationCanceledException) when (_closed || navigation != _navigation || connection != _connection) { return; }
        catch (Exception ex) { connection.Record("Automatic visible folder refresh", ex); return; }
        if (_closed || navigation != _navigation || rows is null) return;
        var baseline = _automaticBaseline;
        _automaticBaseline = rows;
        RenderFolder();
        if (baseline is null) return;
        var previous = baseline.Where(row => !row.IsFolder).ToDictionary(row => row.Id);
        var updated = rows.Where(row => !row.IsFolder && (!previous.TryGetValue(row.Id, out var old) || old != row))
            .OrderByDescending(row => row.Metadata.GetListingSortDate()).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (updated.Length == 0) return;
        var trail = _trail;
        var names = string.Join("、", updated.Take(3).Select(file => file.Name));
        Notify(DesktopNoticeKind.FilesChanged, "云盘文件已更新", updated.Length > 3 ? $"{names} 等 {updated.Length} 个文件" : names,
            "打开", async () =>
            {
                if (_closed || navigation != _navigation) return;
                if (updated.Length == 1) { await PreviewActivatedFileAsync(folder, trail, updated[0]); return; }
                var list = new Microsoft.UI.Xaml.Controls.ListView { MaxHeight = 320, SelectionMode = Microsoft.UI.Xaml.Controls.ListViewSelectionMode.Single, DisplayMemberPath = nameof(CloudEntry.Name), ItemsSource = updated };
                if (await ShowDialogAsync("打开已更新文件", list, "打开") == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary &&
                    navigation == _navigation && list.SelectedItem is CloudEntry item)
                    await PreviewActivatedFileAsync(folder, trail, item);
            }, key: "visible-files-changed");
    }
}
