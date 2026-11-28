namespace SmartCloud.Desktop;

internal sealed record DesktopLaunch(bool Silent = false, bool QuickLesson = false, string? Account = null, string? Path = null,
    string? Update = null, string? UpdateHash = null, string? Error = null, Guid? RestoreAccount = null, long? RestoreDisk = null)
{
    internal static DesktopLaunch Parse(string[] args)
    {
        bool silent = false, quick = false;
        string? account = null, path = null, update = null, hash = null;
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
                case "--account" or "--open" or "--update" or "--update-sha256" or "--restore-account" or "--restore-disk":
                    if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        return new(Error: $"{flag} 缺少参数。");
                    var value = args[i];
                    switch (flag)
                    {
                        case "--account": account = value.Trim(); break;
                        case "--open": path = value; break;
                        case "--update": package = value; break;
                        case "--update-sha256": hash = value; break;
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
        if (hash is not null && update is null) return new(Error: "--update-sha256 必须与 --update 一起使用。");
        return new(silent, quick, account, path, update, hash, RestoreAccount: restoreAccount, RestoreDisk: restoreDisk);
    }
}
