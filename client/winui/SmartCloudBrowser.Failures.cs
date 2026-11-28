using System.Net.Http;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private void NotifyTaskFailure(DesktopTask task, Exception exception, string error, Action? retry = null,
        bool safeRetry = false, Func<Task>? retryWork = null)
    {
        string? details = exception switch
        {
            HttpRequestException { StatusCode: { } status } => $"服务器响应 HTTP {(int)status}。",
            HttpRequestException => "无法连接服务器。",
            SmartCloudProtocolException => "服务器未能完成请求。",
            FileNotFoundException => "文件不存在或已更改。",
            DirectoryNotFoundException => "目录不存在或已更改。",
            UnauthorizedAccessException => "没有访问文件或目录的权限。",
            TimeoutException or OperationCanceledException => "操作超时。",
            ArgumentException => "文件路径、名称或参数无效。",
            IOException => "无法完成读写，或无法确认服务器是否已保存更改。",
            _ => null,
        };
        Func<Task>? action = retry is not null ? () => { retry(); return Task.CompletedTask; } : safeRetry ? retryWork : null;
        Notify(DesktopNoticeKind.Failure, $"{task.Title}失败", details is null ? L(error) : $"{L(error)} {details}",
            action is null ? null : "重试", action);
    }
}
