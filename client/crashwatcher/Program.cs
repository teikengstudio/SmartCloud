using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SmartCloud.Desktop;

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args is not ["--watch"] || !Console.IsInputRedirected) return;
        try
        {
            using var input = Console.OpenStandardInput();
            Span<byte> packet = stackalloc byte[sizeof(long)];
            input.ReadExactly(packet);
            using var process = new SafeProcessHandle((nint)BinaryPrimitives.ReadInt64LittleEndian(packet), ownsHandle: true);
            uint pid = GetProcessId(process);
            if (pid == 0 || pid == (uint)Environment.ProcessId || input.ReadByte() != -1) return;
            // The app did not send a stop byte (normal quit or a dismissed managed dialog).
            // Pipe EOF alone is not proof of a crash: wait for the exact process and inspect its exit status.
            if (DesktopCrashReport.WaitForSingleObject(process, uint.MaxValue) != 0 ||
                !GetExitCodeProcess(process, out uint code) || !IsFatalStatus(code)) return;
            var details = FormattableString.Invariant($"Source: SmartCloud process exit\nExit code: 0x{code:X8}\nSee Windows Event Viewer > Windows Logs > Application for the faulting module and related events.");
            DesktopCrashReport.Show(DesktopCrashReport.Save(pid, details), code);
        }
        catch (Exception) { } // Incomplete startup (no handle), an unavailable desktop, etc.
    }

    // Allowlist crash statuses, not arbitrary nonzero exits (e.g. logoff, cancellation or Task Manager).
    private static bool IsFatalStatus(uint code) => code is
        0xC0000005 or // Access violation
        0xC000001D or // Illegal instruction
        0xC0000094 or // Integer divide by zero
        0xC00000FD or // Stack overflow
        0xC000027B or // WinRT stowed exception
        0xC0000374 or // Heap corruption
        0xC0000409 or // Fast fail / stack buffer overrun
        0xC0000602 or // Fail-fast exception
        0x40000015 or // Fatal application exit
        0xE0434352;   // CLR exception that bypassed the managed dialog

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetProcessId(SafeProcessHandle process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
