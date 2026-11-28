using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace SmartCloud.Desktop;

internal static class DesktopUpdateAssociation
{
    private const string ExtensionKey = @"Software\Classes\.scup";
    private const string ProgId = "SmartCloud.Desktop.UpdatePack.1";
    private const string ProgIdKey = @"Software\Classes\" + ProgId;
    private const string OpenWith = "OpenWithProgids";
    private const string OwnerValue = "SmartCloudOwner";
    private const string Owner = "{4E9A6764-8393-4B95-827D-C90789E55A28}";
    private const string WindowsChoiceKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.scup";
    private const uint ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0;

    // Returns whether our ProgID is the current user's class default, not a Windows user choice.
    internal static bool Register()
    {
        string exe = Path.GetFullPath(Environment.ProcessPath ?? throw new IOException("无法获取 SmartCloud 的可执行文件路径。"));
        using var machineProgId = Registry.LocalMachine.OpenSubKey(ProgIdKey);
        using var existing = Registry.CurrentUser.OpenSubKey(ProgIdKey);
        if (machineProgId is not null || (existing is not null && !IsOwned(existing)))
            throw new InvalidOperationException("SmartCloud 的 .scup 注册标识已被占用；未修改现有注册。");

        try
        {
            using var progId = Registry.CurrentUser.CreateSubKey(ProgIdKey);
            progId.SetValue(OwnerValue, Owner, RegistryValueKind.String);
            progId.SetValue("", "SmartCloud Update Pack", RegistryValueKind.String);
            using var command = progId.CreateSubKey(@"shell\open\command");
            command.SetValue("", $"\"{exe}\" \"%1\"", RegistryValueKind.String);

            using var extension = Registry.CurrentUser.CreateSubKey(ExtensionKey);
            using var openWith = extension.CreateSubKey(OpenWith);
            openWith.SetValue(ProgId, "", RegistryValueKind.String);

            if (HasWindowsChoice()) return false;
            var currentDefault = ReadDefault(extension);
            if (IsOurProgId(currentDefault)) return true;
            using var machineExtension = Registry.LocalMachine.OpenSubKey(ExtensionKey);
            if (currentDefault is not (null or "") || ReadDefault(machineExtension) is not (null or "") ||
                HasDirectVerbs(extension) || HasDirectVerbs(machineExtension)) return false;

            extension.SetValue("", ProgId, RegistryValueKind.String);
            return true;
        }
        finally { Notify(); }
    }

    internal static bool Unregister()
    {
        using (var progId = Registry.CurrentUser.OpenSubKey(ProgIdKey))
            if (!IsOwned(progId)) return false;

        try
        {
            using var extension = Registry.CurrentUser.OpenSubKey(ExtensionKey, writable: true);
            using var openWith = extension?.OpenSubKey(OpenWith, writable: true);
            openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
            if (IsOurProgId(ReadDefault(extension)))
                extension!.DeleteValue("", throwOnMissingValue: false);
            Registry.CurrentUser.DeleteSubKeyTree(ProgIdKey, throwOnMissingSubKey: false);
            return true;
        }
        finally { Notify(); }
    }

    private static object? ReadDefault(RegistryKey? key) => key?.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    private static bool IsOurProgId(object? value) => value is string text && text.Equals(ProgId, StringComparison.OrdinalIgnoreCase);
    private static bool IsOwned(RegistryKey? key) => key?.GetValue(OwnerValue) is string owner && owner == Owner;

    private static bool HasDirectVerbs(RegistryKey? key)
    {
        using var shell = key?.OpenSubKey("shell");
        return shell?.SubKeyCount > 0;
    }

    private static bool HasWindowsChoice()
    {
        // Treat the presence of a choice as reserved for Windows; never interpret its hash or write it.
        using var fileExt = Registry.CurrentUser.OpenSubKey(WindowsChoiceKey);
        using var choice = fileExt?.OpenSubKey("UserChoice");
        using var latest = fileExt?.OpenSubKey("UserChoiceLatest");
        return choice is not null || latest is not null;
    }

    private static void Notify() => SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
