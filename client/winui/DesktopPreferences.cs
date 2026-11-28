using Microsoft.Win32;
using System.Text.Json;

namespace SmartCloud.Desktop;

internal sealed record WelcomeRule(string Path, string Message);
internal sealed record QuickProgramAppearance(string? DisplayName, string? IconPath);

internal sealed record DesktopOptions
{
    public bool AutoStart { get; init; }
    public bool TransferNotifications { get; init; } = true;
    public string[] HiddenSubjects { get; init; } = [];
    public string[] QuickPrograms { get; init; } = [];
    public QuickProgramAppearance?[] QuickProgramAppearance { get; init; } = [];
    internal const int DefaultQuickProgramSlots = 3;
    internal int QuickProgramSlotCount => Math.Max(DefaultQuickProgramSlots, QuickPrograms.Length);
    public WelcomeRule[] WelcomeRules { get; init; } = [];
}

internal sealed class DesktopPreferences
{
    internal static DesktopPreferences Shared { get; } = new();
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YuWang", "desktop-options.json");
    internal DesktopOptions Current { get; private set; }
    internal event Action? Changed;

    private DesktopPreferences()
    {
        try
        {
            var value = File.Exists(PathName) ? JsonSerializer.Deserialize<DesktopOptions>(File.ReadAllBytes(PathName)) : null;
            Current = value is null ? new() : value with
            {
                HiddenSubjects = value.HiddenSubjects ?? [],
                QuickPrograms = value.QuickPrograms ?? [],
                QuickProgramAppearance = value.QuickProgramAppearance ?? [],
                WelcomeRules = value.WelcomeRules ?? [],
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Current = new();
        }
    }

    internal void Update(Func<DesktopOptions, DesktopOptions> update)
    {
        var before = Current;
        var next = update(before);
        if (next == before) return;
        string path = PathName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool startupChanged = next.AutoStart != before.AutoStart;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, next);
                file.Flush(flushToDisk: true);
            }
            if (startupChanged) SetAutoStart(next.AutoStart);
            try { File.Move(temporary, path, overwrite: true); }
            catch
            {
                if (startupChanged) SetAutoStart(before.AutoStart);
                throw;
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        Current = next;
        Changed?.Invoke();
    }

    private static void SetAutoStart(bool enable)
    {
        const string name = "SmartCloud";
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (!enable) { key.DeleteValue(name, throwOnMissingValue: false); return; }
        var path = Environment.ProcessPath ?? throw new IOException("SmartCloud executable path is unavailable.");
        key.SetValue(name, $"\"{path}\" --silent", RegistryValueKind.String);
    }
}
