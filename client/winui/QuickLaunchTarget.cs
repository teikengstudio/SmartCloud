namespace SmartCloud.Desktop;

internal readonly record struct QuickLaunchTarget(string? Executable, string Arguments, Uri? Link)
{
    internal static IReadOnlyList<string> IconExtensions { get; } = [".ico", ".png", ".jpg", ".jpeg", ".bmp", ".gif"];

    internal static bool TryParse(string? value, out QuickLaunchTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(value) || HasControls(value, allowTab: true)) return false;

        value = value.TrimStart(' ', '\t');
        string path;
        string arguments = "";
        if (value[0] == '"')
        {
            int close = value.IndexOf('"', 1);
            if (close < 0 || (close + 1 < value.Length && value[close + 1] is not (' ' or '\t'))) return false;
            path = value[1..close];
            // Keep Windows argument quoting intact; only separate the executable from the argument string.
            arguments = value[(close + 1)..].TrimStart(' ', '\t');
        }
        else
        {
            path = value.TrimEnd(' ', '\t');
            if ((path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                Uri.TryCreate(path, UriKind.Absolute, out var link) && link.Host.Length != 0 && link.IsWellFormedOriginalString())
            {
                target = new(null, "", link);
                return true;
            }
        }

        // An unquoted value is always the whole path, including any embedded spaces.
        if (GetLocalPath(path) is not { } executable || !Path.GetExtension(executable.AsSpan()).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        target = new(executable, arguments, null);
        return true;
    }

    internal static string? GetIconPath(string? value)
    {
        if (GetLocalPath(value?.Trim()) is not { } path) return null;
        var extension = Path.GetExtension(path.AsSpan());
        for (int i = 0; i < IconExtensions.Count; i++)
            if (extension.Equals(IconExtensions[i], StringComparison.OrdinalIgnoreCase)) return path;
        return null;
    }

    private static bool HasControls(string text, bool allowTab = false)
    {
        foreach (char c in text)
            if ((!allowTab || c != '\t') && char.IsControl(c)) return true;
        return false;
    }

    private static string? GetLocalPath(string? path)
    {
        // Reject relative, UNC/device, mapped-network and alternate data stream paths.
        if (path is not { Length: >= 4 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.AsSpan(2).IndexOfAny(":*?\"<>|") >= 0 || HasControls(path))
            return null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            return new DriveInfo(fullPath[..3]).DriveType == DriveType.Network ? null : fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
