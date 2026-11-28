using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SmartCloud.Desktop;

internal static class DesktopCrashReport
{
    internal const byte StopWatcher = 1;

    internal static string? Save(uint pid, string details)
    {
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local.Length == 0) return null;
            var now = DateTimeOffset.UtcNow;
            string folder = Path.Combine(local, "YuWang", "CrashReports");
            Directory.CreateDirectory(folder);
            string name = FormattableString.Invariant($"SmartCloud-{now:yyyyMMdd-HHmmss.fffffff}-{pid}.txt");
            string path = Path.Combine(folder, name);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var report = new StreamWriter(stream);
            report.WriteLine(FormattableString.Invariant($"SmartCloud crash | UTC {now:O} | PID {pid} | Windows {Environment.OSVersion.Version}"));
            report.WriteLine(details);
            return path;
        }
        catch (Exception) { return null; } // A report failure must not hide the crash itself.
    }

    internal static bool Show(string? path, uint? exitCode = null)
    {
        if (!Environment.UserInteractive) return false;
        string message = exitCode is uint code
            ? FormattableString.Invariant($"SmartCloud 已意外关闭（错误代码 0x{code:X8}）。")
            : "SmartCloud 遇到无法恢复的错误，将在关闭此窗口后退出。";
        string details = path is null
            ? "未能保存本地诊断文件。可在 Windows 事件查看器的“应用程序”日志中查找详情。"
            : $"本地诊断文件（未上传）：\n{path}";
        if (exitCode is not null && path is not null)
            details += "\n\n可在 Windows 事件查看器的“应用程序”日志中查看故障模块等详情。";
        const uint iconError = 0x10, setForeground = 0x10000, topmost = 0x40000;
        return MessageBoxW(0, $"{message}\n\n{details}", "SmartCloud · 崩溃报告", iconError | setForeground | topmost) != 0;
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern uint WaitForSingleObject(SafeHandle handle, uint milliseconds);
}
