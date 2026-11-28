using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace SmartCloud.Protocol;

public static class CoursewareLauncher
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".ppt", ".pptx", ".pps", ".ppsx", ".xls", ".xlsx",
        ".odt", ".odp", ".ods", ".rtf", ".txt", ".csv",
        ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".mkv", ".webm", ".mpg", ".mpeg",
        ".mp3", ".wav", ".m4a", ".aac", ".flac", ".wma", ".ogg", ".opus",
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".heif"
    };

    /// <summary>Opens a successfully downloaded file using its Windows association, in response to an explicit UI user action.</summary>
    /// <remarks>The caller owns the download and must keep its location trusted and stable through launch.
    /// This checks the path and extension, not the contents or safety of the associated application.</remarks>
    [SupportedOSPlatform("windows")]
    public static void OpenDownloadedFile(string localFilePath)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Courseware launch requires Windows.");

        ArgumentNullException.ThrowIfNull(localFilePath);
        if (!IsAllowedLocalPath(localFilePath))
            throw new ArgumentException("Use an absolute local drive path with an allowed courseware extension.", nameof(localFilePath));

        string launchPath = ValidateDownloadedFilePath(localFilePath, out bool canOpen);
        if (!canOpen)
            throw new ArgumentException("The canonical path must have an allowed courseware extension.", nameof(localFilePath));

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = launchPath,
            UseShellExecute = true,
            Verb = "open"
        });
    }

    /// <summary>Validates a regular local file path and indicates whether its extension permits association opening.</summary>
    /// <remarks>This checks the path, not the bytes. The caller must supply a verified file in a trusted, stable location.</remarks>
    [SupportedOSPlatform("windows")]
    public static string ValidateDownloadedFilePath(string localFilePath, out bool canOpen)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Courseware launch requires Windows.");

        ArgumentNullException.ThrowIfNull(localFilePath);
        if (!IsLocalPath(localFilePath))
            throw new ArgumentException("Use an absolute local drive file path.", nameof(localFilePath));

        string fullPath = localFilePath.Replace('/', '\\');
        string root = fullPath[..3];
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
            throw new ArgumentException("The file must be on a local drive.", nameof(localFilePath));

        // Check from the root down so a junction or symlink is rejected before accessing its descendants.
        for (int end = fullPath.IndexOf('\\', root.Length); end >= 0; end = fullPath.IndexOf('\\', end + 1))
        {
            if ((File.GetAttributes(fullPath[..end]) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The path must not cross a reparse point.", nameof(localFilePath));
        }

        if ((File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
            throw new ArgumentException("The path must name a regular file, not a directory, device, or reparse point.", nameof(localFilePath));

        // Canonicalization can expand a Windows short name to a different extension.
        string launchPath = Path.GetFullPath(fullPath);
        if (!IsLocalPath(launchPath))
            throw new ArgumentException("The canonical file path is not a safe local path.", nameof(localFilePath));

        canOpen = HasAllowedExtension(fullPath) && HasAllowedExtension(launchPath);
        return launchPath;
    }

    // Windows path syntax only: deterministic on any OS, without touching the file system or shell.
    internal static bool IsAllowedLocalPath(string? path) => IsLocalPath(path) && HasAllowedExtension(path);

    private static bool HasAllowedExtension(string? path) =>
        AllowedExtensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetExtension(path.AsSpan()));

    private static bool IsLocalPath(string? path)
    {
        if (path is null || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] is not ('\\' or '/'))
            return false;

        ReadOnlySpan<char> remaining = path.AsSpan(3);
        while (true)
        {
            int separator = remaining.IndexOfAny('\\', '/');
            ReadOnlySpan<char> part = separator < 0 ? remaining : remaining[..separator];
            if (part.IsEmpty || part[^1] is ' ' or '.' || IsDeviceName(part))
                return false;

            foreach (char c in part)
            {
                if (c < ' ' || c is ':' or '"' or '<' or '>' or '|' or '*' or '?')
                    return false;
            }

            if (separator < 0)
                return true;

            remaining = remaining[(separator + 1)..];
        }
    }

    private static bool IsDeviceName(ReadOnlySpan<char> part)
    {
        int dot = part.IndexOf('.');
        ReadOnlySpan<char> name = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return name.Equals("CON", ignoreCase) || name.Equals("PRN", ignoreCase) ||
            name.Equals("AUX", ignoreCase) || name.Equals("NUL", ignoreCase) ||
            name.Equals("CONIN$", ignoreCase) || name.Equals("CONOUT$", ignoreCase) ||
            (name.Length == 4 && name[3] is (>= '0' and <= '9') or '\u00b9' or '\u00b2' or '\u00b3' &&
                (name[..3].Equals("COM", ignoreCase) || name[..3].Equals("LPT", ignoreCase)));
    }
}
