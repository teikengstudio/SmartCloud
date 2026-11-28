using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SmartCloud.Desktop;

internal sealed class SharedPathAliases(string path)
{
    // ponytail: 001–099, never recycle. A larger namespace needs a new path format.
    private const int Capacity = 99;
    private long[]? _disks;

    internal string? FindAlias(long disk)
    {
        int index = Array.IndexOf(_disks ??= Read(), disk);
        return index < 0 ? null : (index + 1).ToString("D3", CultureInfo.InvariantCulture);
    }

    internal long? FindDisk(int alias)
    {
        var disks = _disks ??= Read();
        if (alias > disks.Length) // Another desktop session may have appended entries.
            disks = _disks = Read();
        return alias > 0 && alias <= disks.Length ? disks[alias - 1] : null;
    }

    internal void Remember(HashSet<long> observed)
    {
        if (observed.Count == 0) return;
        var disks = _disks ??= Read();
        if (disks.Length == Capacity || observed.IsSubsetOf(disks)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Read again under the writer lock so concurrent Windows sessions can't reuse a slot.
        using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        disks = Read();
        long[] added = observed.Except(disks).Order().Take(Capacity - disks.Length).ToArray();
        if (added.Length == 0) { _disks = disks; return; }

        long[] next = [.. disks, .. added];
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, next);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            _disks = next;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private long[] Read()
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var disks = JsonSerializer.Deserialize<long[]>(file);
            if (disks is null || disks.Length > Capacity || disks.Any(disk => disk <= 0) || disks.Distinct().Count() != disks.Length)
                throw new InvalidDataException("Invalid shared drive alias map.");
            return disks;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }
}

internal static class CloudPathSyntax
{
    internal static bool IsStaffLogin(string? value) => value is { Length: 5 } && value.All(char.IsAsciiDigit);

    internal static bool IsSharedAlias(string? value) => value is ['0', var tens, var ones] &&
        char.IsAsciiDigit(tens) && char.IsAsciiDigit(ones);

    internal static string[]? Split(string? value)
    {
        if (value is null) return [];
        if (value.Length > 4096 || value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal)) return null;
        var parts = value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 48 || !parts.All(IsPart) ? null : parts;
    }

    internal static string? Format(string root, IEnumerable<string> names)
    {
        var path = new System.Text.StringBuilder(root);
        int count = 1;
        foreach (string name in names)
        {
            if (!IsPart(name) || ++count > 48 || path.Length + 1 + name.Length > 4096) return null;
            path.Append('\\').Append(name);
        }
        return path.ToString();
    }

    private static bool IsPart(string part) => part.Length <= 255 && !string.IsNullOrWhiteSpace(part) && part.Trim() is not ("." or "..") &&
        !part.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
}
