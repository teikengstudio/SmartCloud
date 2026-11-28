using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.Win32.SafeHandles;

namespace SmartCloud.Desktop;

internal static class DesktopCrash
{
    private static int initialized;
    private static int reporting;
    private static int dialogDismissed;
    private static Process? nativeWatcher;

    internal static void Initialize(Application app)
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.IsTerminating) ReportFatal("AppDomain.UnhandledException", () => args.ExceptionObject as Exception);
        };
        app.UnhandledException += (_, args) => ReportFatal("WinUI.UnhandledException", () => args.Exception);
        // Leave the WinUI event unhandled. The runtime owns termination.
    }

    internal static void StartNativeWatcher()
    {
        Process? child = null;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SmartCloud.CrashWatcher.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.SystemDirectory,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            };
            start.ArgumentList.Add("--watch");
            child = Process.Start(start);
            if (child is null) return;
            var input = child.StandardInput.BaseStream;
            // Transfer a real, non-inheritable wait/query handle, not a reusable PID. The
            // watcher needs no app credentials, command line, or access to process memory.
            const uint synchronizeAndQuery = 0x00100000 | 0x1000;
            nint self = GetCurrentProcess();
            if (!DuplicateHandle(self, self, child.SafeHandle, out nint handle, synchronizeAndQuery, false, 0)) return;
            Span<byte> packet = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(packet, handle.ToInt64());
            input.Write(packet);
            input.Flush();
            Volatile.Write(ref nativeWatcher, child);
            child = null;
            if (Volatile.Read(ref dialogDismissed) != 0) StopNativeWatcher();
        }
        catch (Exception) { } // Missing or blocked watcher must not prevent SmartCloud starting.
        finally
        {
            if (child is not null)
            {
                try { child.StandardInput.Dispose(); } catch (Exception) { }
                child.Dispose();
            }
        }
    }

    internal static void StopNativeWatcher()
    {
        using var child = Interlocked.Exchange(ref nativeWatcher, null);
        if (child is null) return;
        try
        {
            using var writer = child.StandardInput;
            writer.BaseStream.WriteByte(DesktopCrashReport.StopWatcher);
            writer.BaseStream.Flush();
            // Normally returns immediately; release companion binaries before the updater swaps folders.
            DesktopCrashReport.WaitForSingleObject(child.SafeHandle, 1000);
        }
        catch (Exception) { }
    }

    private static void ReportFatal(string source, Func<Exception?> getException)
    {
        if (Interlocked.Exchange(ref reporting, 1) != 0) return;
        string? path = null;
        try
        {
            var details = new StringBuilder(FormattableString.Invariant($"Source: {source}\nApp: {typeof(DesktopCrash).Assembly.GetName().Version}\n.NET: {Environment.Version}\n"));
            // Do not use exception messages, Data, ToString(), source-file paths, or runtime state.
            // They can contain URLs, file names, account identifiers, cookies, or credentials.
            var exception = getException();
            if (exception is null) details.AppendLine("No managed exception object was available.");
            for (int depth = 0; exception is not null && depth < 8; depth++, exception = exception.InnerException)
            {
                details.AppendLine(FormattableString.Invariant($"{exception.GetType().FullName} (0x{exception.HResult:X8})"));
                var stack = new StackTrace(exception, fNeedFileInfo: false);
                for (int index = 0; index < Math.Min(stack.FrameCount, 40); index++)
                {
                    var frame = stack.GetFrame(index);
                    var method = frame?.GetMethod();
                    if (method is not null)
                        details.AppendLine(FormattableString.Invariant($"  {method.DeclaringType?.FullName}.{method.Name} (IL {frame!.GetILOffset()})"));
                }
            }
            path = DesktopCrashReport.Save((uint)Environment.ProcessId, details.ToString());
        }
        catch (Exception) { }

        try
        {
            using var dismissed = new ManualResetEvent(false);
            new Thread(() =>
            {
                try
                {
                    if (DesktopCrashReport.Show(path)) Volatile.Write(ref dialogDismissed, 1);
                }
                catch (Exception) { }
                finally { dismissed.Set(); }
            })
            { IsBackground = true }.Start();
            // Never pump the failed XAML thread's window messages while showing the dialog.
            DesktopCrashReport.WaitForSingleObject(dismissed.SafeWaitHandle, uint.MaxValue);
            if (Volatile.Read(ref dialogDismissed) != 0) StopNativeWatcher();
        }
        catch (Exception) { } // Preserve the original failure and allow normal fatal termination.
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint source, SafeProcessHandle targetProcess,
        out nint target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
