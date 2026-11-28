using System.Diagnostics;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;
using SmartCloud.Client;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

internal enum DesktopTaskOutcome { Succeeded, Cancelled, Failed }

public sealed class DesktopTask(string title) : INotifyPropertyChanged
{
    public string Title { get; } = title;
    public string Status { get; private set; } = "排队中";
    public bool IsFinished { get; private set; }
    internal bool IsTransferring { get; private set; }
    internal int? TransferPercent { get; private set; }
    private CancellationTokenSource? _transferCancellation;
    private DesktopTransferNotifications.Transfer? _transferNotice;
    private bool _transferStarted;
    private Action? _open;
    internal static event Action? Changed;
    internal static void NotifyChanged() => Changed?.Invoke();
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void TrackCancellation(CancellationTokenSource source) => _transferCancellation = source;

    // The transfer work sets its destination before returning; Finish runs on the UI thread after awaiting that work.
    internal void SetOpen(Action open) => _open = open;

    internal void SetOpenFile(string verifiedLocalPath) => SetOpen(() => DesktopFileOpen.OpenOrReveal(verifiedLocalPath));

    internal void SetOpenDirectory(string directory) => SetOpen(() => OpenLocalDirectory(directory));

    private static void OpenLocalDirectory(string directory)
    {
        CloudContent.ValidateLocalDirectory(directory, create: false);
        using var process = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
    }

    internal bool BeginTransfer()
    {
        if (_transferStarted) return false;
        _transferStarted = true;
        return true;
    }

    internal void ReportTransfer(string text, string status, int? percent = null, string? bytes = null)
    {
        if (IsFinished || _transferCancellation?.IsCancellationRequested == true) return;
        Update(text, transfer: true, percent: percent);
        if (DesktopTransferNotifications.IsEnabled)
            (_transferNotice ??= new()).Report(Title, status, percent, bytes, CancelTransfer);
    }

    private void CancelTransfer() => _transferCancellation?.Cancel();

    internal void Finish(DesktopTaskOutcome outcome)
    {
        if (IsFinished) return;
        string status = outcome switch
        {
            DesktopTaskOutcome.Succeeded => "已完成",
            DesktopTaskOutcome.Cancelled => "已取消",
            _ => "失败",
        };
        _transferCancellation = null;
        if (_transferNotice is not null || _transferStarted && DesktopTransferNotifications.IsEnabled)
            (_transferNotice ??= new()).Finish(Title, status, outcome == DesktopTaskOutcome.Succeeded ? _open : null);
        _transferNotice = null;
        _open = null;
        Update(status, finished: true);
    }

    internal void Update(string status, bool finished = false, bool transfer = false, int? percent = null)
    {
        if (IsFinished || (Status == status && IsFinished == finished && IsTransferring == transfer && TransferPercent == percent))
            return;
        IsFinished = finished;
        IsTransferring = transfer;
        TransferPercent = percent;
        if (Status != status)
        {
            Status = status;
            PropertyChanged?.Invoke(this, new(nameof(Status)));
        }
        NotifyChanged();
    }
}

public sealed partial class SmartCloudBrowser
{
    private static readonly ObservableCollection<DesktopTask> SessionTasks = [];
    private static readonly SolidColorBrush IdleDot = new(Microsoft.UI.Colors.Gray);
    private static readonly SolidColorBrush RunningDot = new(Microsoft.UI.Colors.DodgerBlue);
    private static readonly SolidColorBrush GoodDot = new(Microsoft.UI.Colors.SeaGreen);
    private static readonly SolidColorBrush FailedDot = new(Microsoft.UI.Colors.IndianRed);
    private Storyboard? _taskBreathing;
    private readonly UISettings _taskUiSettings = new();

    private static DesktopTask? AddTask(string operation, string? subject)
    {
        // Refresh also runs on each navigation; only user operations belong in the task history.
        string? title = operation switch
        {
            "Refresh" => null,
            "Copy files" => "准备复制文件",
            "Prepare drag" => "准备拖出文件",
            "Upload files" => "上传文件",
            "Move items" => "移动项目",
            "Delete items" => "删除项目",
            "Create folder" => "新建文件夹",
            "Rename item" => "重命名",
            "Undo rename" => "撤销重命名",
            "Copy to folder" => "复制到文件夹",
            "Download files" => "下载文件",
            "Preview file" => "预览文件",
            "Read properties" => "读取属性",
            "Read account drives" => "读取云盘",
            "Enroll account" => "登录账户",
            "Edit account" => "编辑账户",
            "Remove account" => "移除账户",
            _ => operation,
        };
        if (title is null)
            return null;
        var task = new DesktopTask(subject is null ? title : $"{title}：{subject}");
        SessionTasks.Insert(0, task);
        for (int i = SessionTasks.Count - 1; i >= 100; i--)
            if (SessionTasks[i].IsFinished)
                SessionTasks.RemoveAt(i);
        DesktopTask.NotifyChanged();
        return task;
    }

    private void Tasks_Opening(object sender, object e) =>
        TasksEmpty.Visibility = SessionTasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void InitializeTaskStatus()
    {
        TaskItems.ItemsSource = SessionTasks;
        DesktopTask.Changed += UpdateTaskStatus;
        UpdateTaskStatus();
    }

    private void DetachTaskStatus()
    {
        DesktopTask.Changed -= UpdateTaskStatus;
        _taskBreathing?.Stop();
    }

    private void UpdateTaskStatus()
    {
        int busy = 0;
        DesktopTask? transfer = null;
        foreach (var task in SessionTasks)
        {
            if (task.IsFinished) continue;
            busy++;
            if (task.IsTransferring) transfer ??= task;
        }

        string? last = SessionTasks.Count != 0 ? SessionTasks[0].Status : null;
        TaskHealthDot.Fill = busy > 0 ? RunningDot : last switch { "失败" => FailedDot, "已完成" => GoodDot, _ => IdleDot };
        string summary = busy > 0 ? $"{busy} 个任务进行中" : last is null ? "暂无任务" : $"最近任务：{last}";
        string label = transfer?.Status ?? "任务列表";
        TaskStatusText.Text = label;
        string description = transfer is null ? $"任务列表，{summary}" : $"任务列表，{summary}，{label}";
        AutomationProperties.SetName(TaskStatusButton, description);
        ToolTipService.SetToolTip(TaskStatusButton, description);
        TaskTransferBar.Visibility = transfer is null ? Visibility.Collapsed : Visibility.Visible;
        TaskTransferBar.IsIndeterminate = transfer is { TransferPercent: null };
        TaskTransferBar.Value = transfer?.TransferPercent ?? 0;

        if (busy > 0 && _taskUiSettings.AnimationsEnabled)
        {
            if (_taskBreathing is not null) return;
            var fade = new DoubleAnimation
            {
                From = 1,
                To = 0.35,
                Duration = new Duration(TimeSpan.FromMilliseconds(650)),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(fade, TaskHealthDot);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _taskBreathing = new Storyboard();
            _taskBreathing.Children.Add(fade);
            _taskBreathing.Begin();
        }
        else if (_taskBreathing is not null)
        {
            _taskBreathing.Stop();
            _taskBreathing = null;
        }
    }

    private async Task<string> DownloadToCacheAsync(SmartCloudConnection connection, CloudFolder folder, CloudEntry entry,
        DesktopTask? task, CancellationToken ct)
    {
        var progress = TransferProgress(task, "下载", entry.Name, ct);
        string path = await connection.Content.GetLocalPathAsync(folder, entry, ct, progress).ConfigureAwait(false);
        task?.SetOpenFile(path);
        return path;
    }

    private async Task<CloudContent.VerifiedUpload?> UploadFromPathAsync(SmartCloudConnection connection, CloudFolder folder,
        string path, DesktopTask? task, CancellationToken ct, bool trackCopy = false, CloudContent.VerifiedUpload? expected = null)
    {
        if (!_workspace.AllowPlainFtp) throw new InvalidOperationException();
        var progress = TransferProgress(task, "上传", Path.GetFileName(path), ct);
        CloudContent.VerifiedUpload? result = null;
        if (trackCopy)
            result = await connection.Content.UploadNewFileAsync(folder, path, true, ct, expected, progress).ConfigureAwait(false);
        else
            await connection.Content.UploadAsync(folder, path, true, ct, progress).ConfigureAwait(false);
        task?.SetOpen(() => OpenUploadDestination(connection, folder));
        return result;
    }

    private static void OpenUploadDestination(SmartCloudConnection connection, CloudFolder folder)
    {
        if (connection != SmartCloudWorkspace.Shared.Connection || !connection.Catalog.Accounts.Any(account => account.Id == folder.AccountId))
            return;
        string drive = connection.Drives(folder.AccountId).FirstOrDefault(drive => drive.DiskId == folder.DiskId)?.Name ?? "云盘";
        CloudFolder root = folder with { FolderId = 0 };
        SmartCloudCrumb[] trail = folder == root
            ? [.. HomeTrail(), new(drive, root)]
            : [.. HomeTrail(), new(drive, root), new("上传位置", folder)];
        DesktopApp.Instance.OpenWindow(connection, trail);
    }

    private IProgress<(long Received, long? Total)>? TransferProgress(DesktopTask? task, string verb, string name, CancellationToken ct)
    {
        if (task is null) return null;
        var queue = DispatcherQueue;
        if (task.BeginTransfer())
            queue.TryEnqueue(() =>
            {
                if (!ct.IsCancellationRequested) task.ReportTransfer($"{verb} {name}", $"正在准备{verb} {name}");
            });
        return new FileTransferProgress(queue, task, verb, name, ct);
    }

    private sealed class FileTransferProgress(Microsoft.UI.Dispatching.DispatcherQueue queue, DesktopTask task, string verb, string name,
        CancellationToken ct) : IProgress<(long Received, long? Total)>
    {
        private long _lastReport = long.MinValue;

        public void Report((long Received, long? Total) value)
        {
            if (ct.IsCancellationRequested) return;
            long now = Environment.TickCount64;
            long previous = Interlocked.Read(ref _lastReport);
            bool complete = value.Total is long size && value.Received >= size;
            if (!complete && previous != long.MinValue && now - previous < 100) return;
            Interlocked.Exchange(ref _lastReport, now);
            queue.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested || task.IsFinished) return;
                var received = DesktopText.FormatSize(value.Received);
                int? percent = value.Total is long total
                    ? total > 0 ? (int)Math.Clamp(100d * value.Received / total, 0, 100) : 100 : null;
                string bytes = value.Total is long known ? $"{received} / {DesktopText.FormatSize(known)}" : received;
                string status = $"{verb} {name}";
                string text = percent is int amount ? $"{status} · {amount}%（{bytes}）" : $"{status} · {bytes}";
                task.ReportTransfer(text, status, percent, bytes);
            });
        }
    }
}
