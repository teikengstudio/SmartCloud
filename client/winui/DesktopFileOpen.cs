using System.ComponentModel;
using System.Diagnostics;
using SmartCloud.Protocol;

namespace SmartCloud.Desktop;

internal static class DesktopFileOpen
{
    /// <summary>Hands a verified local file to its associated app or Explorer. Throws if no handoff is made.</summary>
    /// <remarks>The caller must keep the verified bytes in a trusted, stable location. Success does not imply rendering.</remarks>
    internal static void OpenOrReveal(string verifiedLocalPath)
    {
        string path = CoursewareLauncher.ValidateDownloadedFilePath(verifiedLocalPath, out bool canOpen);
        if (canOpen)
        {
            try
            {
                // ShellExecute can succeed without creating a process (for example, with a running viewer).
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
                return;
            }
            catch (Win32Exception ex) when (CanRetryWithExplorer(ex.NativeErrorCode))
            {
                // A missing viewer and a missing target can produce the same error. Validate again before retrying.
                string currentPath = CoursewareLauncher.ValidateDownloadedFilePath(verifiedLocalPath, out bool stillCanOpen);
                if (!stillCanOpen || !string.Equals(path, currentPath, StringComparison.Ordinal))
                    throw new IOException("The verified local file path changed before opening.", ex);
            }
        }

        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!Path.IsPathFullyQualified(windowsDirectory))
            throw new IOException("The Windows directory is unavailable.");

        var start = new ProcessStartInfo(Path.Combine(windowsDirectory, "explorer.exe"))
        {
            UseShellExecute = false,
            // Always quote the validated path: Explorer also treats commas and equals signs as syntax.
            Arguments = canOpen ? $"\"{path}\"" : $"/select,\"{path}\"",
            WorkingDirectory = windowsDirectory
        };
        using var explorer = Process.Start(start) ?? throw new IOException("Windows Explorer did not start.");
    }

    private static bool CanRetryWithExplorer(int error) => error is
        2 or 3 or                         // missing executable/path (also returned for a missing target)
        11 or 193 or 216 or               // bad or incompatible application image
        31 or 1155 or                     // no association
        126 or 127 or 1157 or             // missing handler module or entry point
        1156;                            // failed DDE handoff
}
