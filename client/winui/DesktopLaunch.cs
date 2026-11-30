namespace SmartCloud.Desktop;

internal sealed record DesktopLaunch(bool Silent = false, bool QuickLesson = false, string? Account = null, string? Path = null,
    string? Update = null, string? Error = null, Guid? RestoreAccount = null, long? RestoreDisk = null,
    bool SilentUpdate = false, bool AllowUntrustedUpdate = false)
{
    internal static DesktopLaunch Parse(string[] args)
    {
        if (Array.IndexOf(args, "--update") >= 0)
        {
            bool allowUntrusted = args.Length == 3 && args[2] == "--allow-untrusted-update";
            if ((args.Length != 2 && !allowUntrusted) || args[0] != "--update" ||
                string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
                return new(SilentUpdate: true, Error: "用法：SmartCloud.exe --update <更新包> [--allow-untrusted-update]");
            try { return new(Update: System.IO.Path.GetFullPath(args[1]), SilentUpdate: true, AllowUntrustedUpdate: allowUntrusted); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            { return new(SilentUpdate: true, Error: "更新包路径无效。"); }
        }
        bool silent = false, quick = false;
        string? account = null, path = null, update = null;
        Guid? restoreAccount = null;
        long? restoreDisk = null;
        for (int i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            string? package = null;
            switch (flag)
            {
                case "--silent": silent = true; continue;
                case "--quick-lesson": quick = true; continue;
                case "--account" or "--open" or "--restore-account" or "--restore-disk":
                    if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        return new(Error: $"{flag} 缺少参数。");
                    var value = args[i];
                    switch (flag)
                    {
                        case "--account": account = value.Trim(); break;
                        case "--open": path = value; break;
                        case "--restore-account": if (Guid.TryParse(value, out var id)) restoreAccount = id; else return new(Error: "恢复账户无效。"); break;
                        case "--restore-disk": if (long.TryParse(value, out var disk) && disk > 0) restoreDisk = disk; else return new(Error: "恢复云盘无效。"); break;
                    }
                    break;
                default:
                    if (args.Length != 1 || flag.StartsWith("--", StringComparison.Ordinal) || !DesktopUpdate.IsScupPackage(flag))
                        return new(Error: $"未知启动参数：{flag}");
                    package = flag;
                    break;
            }
            if (package is not null)
            {
                // Resolve relative paths in the sending process, before forwarding activation.
                try { update = System.IO.Path.GetFullPath(package); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return new(Error: "更新包路径无效。"); }
            }
        }
        return new(silent, quick, account, path, update, RestoreAccount: restoreAccount, RestoreDisk: restoreDisk);
    }
}
