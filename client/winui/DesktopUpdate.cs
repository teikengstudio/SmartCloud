using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmartCloud.Desktop;

internal static partial class DesktopUpdate
{
    private const string Exe = "SmartCloud.exe";
    private const string Inventory = ".smartcloud-update-inventory";
    private const string UpdateStorage = ".smartcloud-update";
    private const string ReadyVariable = "SMARTCLOUD_UPDATE_READY";
    private const string ReadyPipe = "SmartCloud.Update.";
    private const int MaxEntries = 4096;
    private const long MaxZip = 512L << 20, MaxEntry = 256L << 20, MaxExpanded = 1L << 30;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex SafeName = new(@"\A[A-Za-z0-9_ .-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex DeviceName = new(@"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Hex = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string Storage(string root) => Path.Combine(root, UpdateStorage);
    private static string Transaction(string root, string id) => Path.Combine(Storage(root), id);
    private static string Work => Path.Combine(Local, "SmartCloud.Update");
    private static string Next(string root, string id) => Path.Combine(Transaction(root, id), "new");
    private static string Job(string id) => Path.Combine(Work, id);

    internal sealed class Staged : IDisposable
    {
        internal Staged(string root, string id, string inventoryHash) => (Root, Id, InventoryHash) = (root, id, inventoryHash);
        internal string Root { get; }
        internal string Id { get; }
        internal string InventoryHash { get; }
        internal bool Released { get; set; }

        public void Dispose()
        {
            lock (this)
            {
                if (Released) return;
                Released = true;
                DiscardVerifiedStage(Root, Id, InventoryHash);
            }
        }
    }

    internal static bool IsScupPackage(string path) => Path.GetExtension(path.AsSpan()).Equals(".scup", StringComparison.OrdinalIgnoreCase);

    internal static bool IsUpdateFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception;

    internal static void LogSilentUpdate(string message)
    {
        try
        {
            try { Console.Error.WriteLine(message); } catch (IOException) { }
            using var identity = WindowsIdentity.GetCurrent();
            RequireTrustedLocation(Local, identity.User!, allowRemovable: false);
            EnsurePrivate(Work, identity.User!);
            string path = Path.Combine(Work, "update.log");
            if (Exists(path))
            {
                CheckLocalPath(path, directory: false);
                if (new FileInfo(path).Length >= (256 << 10)) File.Delete(path);
            }
            File.AppendAllText(path, $"{DateTimeOffset.Now:O}  {message.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}");
        }
        catch (Exception ex) when (IsUpdateFailure(ex)) { }
    }

    internal static async Task<Staged?> StageAsync(string package, Func<PackageSignature, Task<bool>> confirmUntrusted, CancellationToken ct)
    {
        try
        {
            // Verify and extract from the same open handle, including across any user confirmation.
            using var source = await Task.Run(() => OpenPackage(package), ct);
            var buffer = new byte[64 * 1024];
            var (count, signature) = await Task.Run(() =>
            {
                var (entries, commentLength) = CheckZipDirectory(source);
                return (entries, CheckSignature(source, commentLength, buffer, ct));
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (signature != PackageSignature.Verified && !await confirmUntrusted(signature)) return null;
            return await Task.Run(() => Stage(source, buffer, count, ct), ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or BadImageFormatException or KeyNotFoundException)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static FileStream OpenPackage(string package)
    {
        string path = Path.GetFullPath(package);
        if (!IsScupPackage(path) && !Path.GetExtension(path.AsSpan()).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a local .scup or .zip update package.");
        CheckLocalPath(path, directory: false);
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        try
        {
            if (source.Length is <= 0 or > MaxZip)
                throw new InvalidDataException("The update package exceeds the 512 MiB limit or is empty.");
            return source;
        }
        catch { source.Dispose(); throw; }
    }

    private static Staged Stage(FileStream source, byte[] buffer, int count, CancellationToken ct)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var pins = new DirectoryPins();
        string root = ValidateInstall(identity, pins);
        source.Position = 0;
        using var zip = new ZipArchive(source, ZipArchiveMode.Read);
        if (zip.Entries.Count != count) throw new InvalidDataException("Inconsistent ZIP directory.");
        string id = Guid.NewGuid().ToString("N");
        string transaction = Transaction(root, id);
        string target = Next(root, id);
        var items = new Dictionary<string, (string Name, ZipArchiveEntry? File, bool Explicit)>(Paths);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            bool directory = name.EndsWith('/');
            if (directory) name = name[..^1];
            var parts = name.Split('/');
            if (parts.Length > 12 || parts.Any(p => !IsSafeName(p)) || Paths.Equals(parts[0], Inventory) || Paths.Equals(parts[0], UpdateStorage))
                throw new InvalidDataException("The ZIP contains an unsafe or reserved path.");
            string relative = string.Join('\\', parts);
            if (Path.Combine(target, relative).Length >= 248)
                throw new InvalidDataException("An update path is too long.");
            int type = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((entry.ExternalAttributes & ((int)FileAttributes.ReparsePoint | (int)FileAttributes.Device)) != 0 ||
                ((entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 && !directory) ||
                (type != 0 && type != (directory ? 0x4000 : 0x8000)))
                throw new InvalidDataException("Links, reparse points and special files are not accepted in updates.");
            if (entry.Length < 0 || entry.Length > MaxEntry || (directory && entry.Length != 0) || (total += entry.Length) > MaxExpanded)
                throw new InvalidDataException("The ZIP exceeds the expanded size limit (1 GiB total, 256 MiB per file).");
            for (int end = relative.IndexOf('\\'); end >= 0; end = relative.IndexOf('\\', end + 1))
                Add(relative[..end], null, explicitlyNamed: false);
            Add(relative, directory ? null : entry, explicitlyNamed: true);
        }
        if (items.Count > MaxEntries || new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < total + (64L << 20))
            throw new IOException("The update has too many paths or the install volume has insufficient free space.");

        var made = new List<string>(items.Count + 1);
        EnsurePrivate(Storage(root), identity.User!);
        pins.Add(Storage(root));
        RequirePrivate(Storage(root), identity.User!);
        CreatePrivate(transaction, identity.User!);
        try
        {
            Directory.CreateDirectory(target);
            var inventory = new StringBuilder();
            foreach (var item in items.Values.Where(x => x.File is null).OrderBy(x => x.Name.Length))
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(target, item.Name));
                made.Add(item.Name);
                inventory.Append("D ").AppendLine(item.Name);
            }
            foreach (var item in items.Values.Where(x => x.File is not null))
            {
                ct.ThrowIfCancellationRequested();
                using var input = item.File!.Open();
                using var output = new FileStream(Path.Combine(target, item.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                made.Add(item.Name);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long written = 0;
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((written += read) > item.File.Length) throw new InvalidDataException("ZIP data exceeds its declared length.");
                    output.Write(buffer, 0, read);
                    digest.AppendData(buffer, 0, read);
                }
                if (written != item.File.Length) throw new InvalidDataException("ZIP data is truncated.");
                output.Flush(flushToDisk: true);
                inventory.Append(Convert.ToHexString(digest.GetHashAndReset())).Append(' ').AppendLine(item.Name);
            }
            ValidateRuntime(target);
            ct.ThrowIfCancellationRequested();
            byte[] manifest = Encoding.ASCII.GetBytes(inventory.ToString());
            using (var output = new FileStream(Path.Combine(target, Inventory), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                made.Add(Inventory);
                output.Write(manifest);
                output.Flush(flushToDisk: true);
            }
            return new Staged(root, id, Convert.ToHexString(SHA256.HashData(manifest)));
        }
        catch
        {
            DiscardCreated(target, made);
            DiscardCreated(transaction, []);
            throw;
        }

        void Add(string path, ZipArchiveEntry? file, bool explicitlyNamed)
        {
            if (items.TryGetValue(path, out var existing))
            {
                if (existing.Name != path || existing.File is not null || file is not null || (existing.Explicit && explicitlyNamed))
                    throw new InvalidDataException("The ZIP contains duplicate or conflicting paths.");
                if (!explicitlyNamed) return;
            }
            items[path] = (path, file, explicitlyNamed);
        }
    }

    private static bool IsSafeName(string name) => name.Length is > 0 and <= 120 && name[0] != ' ' &&
        name[^1] is not (' ' or '.') && SafeName.IsMatch(name) &&
        !DeviceName.IsMatch(name.Split('.', 2)[0].TrimEnd());

    // Bound the central directory before ZipArchive materializes entry objects. This format needs neither ZIP64 nor split archives.
    private static (int Entries, int CommentLength) CheckZipDirectory(FileStream source)
    {
        var end = new byte[(int)Math.Min(source.Length, 22 + ushort.MaxValue)];
        source.Position = source.Length - end.Length;
        source.ReadExactly(end);
        for (int i = end.Length - 22; i >= 0; i--)
        {
            var header = end.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x06054B50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[20..]) != header.Length - 22) continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == 0 &&
                BinaryPrimitives.ReadUInt16LittleEndian(header[8..]) == count && count is > 0 and <= MaxEntries &&
                size <= (8 << 20) && (long)offset + size == source.Length - header.Length) return (count, header.Length - 22);
            break;
        }
        throw new InvalidDataException("Invalid or oversized ZIP directory; split and ZIP64 archives are not supported.");
    }

    private static byte[] Hash(Stream stream, byte[] buffer, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return hash.GetHashAndReset();
    }

    private static void ValidateRuntime(string root, bool staged = true)
    {
        foreach (string name in new[] { Exe, "SmartCloud.dll", "SmartCloud.Core.dll", "SmartCloud.Protocol.dll", "SmartCloud.ClassIsland.dll",
            "SmartCloud.pri", "SmartCloud.deps.json", "SmartCloud.runtimeconfig.json", "Microsoft.WinUI.dll", "WinRT.Runtime.dll",
            "Microsoft.Windows.SDK.NET.dll", "Microsoft.WindowsAppRuntime.Bootstrap.Net.dll", "Microsoft.WindowsAppRuntime.Bootstrap.dll",
            "Assets\\SmartCloud.ico" }) Required(root, name);
        CheckPe(root, Exe, native: true);
        using (var pe = new PEReader(File.OpenRead(Path.Combine(root, "SmartCloud.dll"))))
        {
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly || metadata.GetString(metadata.GetAssemblyDefinition().Name) != "SmartCloud")
                throw new InvalidDataException("Unexpected desktop assembly identity.");
        }
        if (staged)
        {
            foreach (string bundled in new[] { "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll",
                "System.Windows.Forms.dll", "Microsoft.UI.Xaml.dll", "Microsoft.WindowsAppRuntime.dll", "vcruntime140.dll", "vcruntime140_1.dll" })
                if (File.Exists(Path.Combine(root, bundled)))
                    throw new InvalidDataException("The update must use the external desktop, Windows App and VC++ runtimes.");
        }

        using var config = ReadJson(root, "SmartCloud.runtimeconfig.json");
        var options = config.RootElement.GetProperty("runtimeOptions");
        if (options.GetProperty("tfm").GetString() != "net10.0" || options.TryGetProperty("includedFrameworks", out _) ||
            options.TryGetProperty("framework", out _) || options.TryGetProperty("additionalProbingPaths", out _))
            throw new InvalidDataException("Expected a framework-dependent .NET Desktop 10 publish.");
        var frameworks = new HashSet<string>(StringComparer.Ordinal) { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" };
        foreach (var framework in options.GetProperty("frameworks").EnumerateArray())
        {
            if (!frameworks.Remove(framework.GetProperty("name").GetString()!) ||
                !Version.TryParse(framework.GetProperty("version").GetString(), out var version) || version.Major != 10 || version.Minor != 0)
                throw new InvalidDataException("Expected .NET 10 and .NET Desktop 10 shared frameworks.");
        }
        if (frameworks.Count != 0) throw new InvalidDataException("The .NET Desktop runtime declaration is incomplete.");

        using var deps = ReadJson(root, "SmartCloud.deps.json");
        const string rid = ".NETCoreApp,Version=v10.0/win-x64";
        if (deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString() != rid)
            throw new InvalidDataException("The publish dependency target must be exactly win-x64.");
        var target = deps.RootElement.GetProperty("targets").GetProperty(rid);
        if (!target.TryGetProperty("Microsoft.WindowsAppSDK.WinUI/2.7.0", out _) ||
            !target.TryGetProperty("Microsoft.WindowsAppSDK.Foundation/2.7.0", out _))
            throw new InvalidDataException("Expected Windows App SDK 2.7.");
        CheckPe(root, "Microsoft.WindowsAppRuntime.Bootstrap.dll", native: true);
        foreach (var library in target.EnumerateObject())
        {
            if (library.Value.TryGetProperty("runtimeTargets", out var targets) && targets.EnumerateObject().Any())
                throw new InvalidDataException("A publish must resolve runtime-specific assets to win-x64.");
            foreach (string kind in new[] { "runtime", "native", "resources" })
            {
                if (!library.Value.TryGetProperty(kind, out var assets)) continue;
                foreach (var asset in assets.EnumerateObject())
                {
                    string name = Path.GetFileName(asset.Name);
                    if (name == "_._") continue;
                    if (!IsSafeName(name)) throw new InvalidDataException("Unsafe path in the runtime dependencies.");
                    if (kind == "resources")
                    {
                        string? locale = asset.Value.GetProperty("locale").GetString();
                        if (locale is null || !IsSafeName(locale)) throw new InvalidDataException("Invalid resource locale.");
                        name = Path.Combine(locale, name);
                    }
                    Required(root, name);
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) CheckPe(root, name, native: kind == "native");
                }
            }
        }
        // Also check binaries declared outside deps.json, without demanding x64 from pure AnyCPU assemblies.
        if (staged)
            foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
                if (Path.GetExtension(path) is string ext && (Paths.Equals(ext, ".dll") || Paths.Equals(ext, ".exe")))
                    CheckPe(root, Path.GetFileName(path), native: Paths.Equals(ext, ".exe"));
    }

    private static void Required(string root, string relative)
    {
        string file = Path.Combine(root, relative);
        CheckLocalPath(file, directory: false);
        if (new FileInfo(file).Length == 0) throw new InvalidDataException($"Empty publish dependency: {relative}");
    }

    private static JsonDocument ReadJson(string root, string relative)
    {
        using var stream = File.OpenRead(Path.Combine(root, relative));
        if (stream.Length > (2 << 20)) throw new InvalidDataException($"Oversized publish dependency: {relative}");
        return JsonDocument.Parse(stream);
    }

    private static void CheckPe(string root, string relative, bool native)
    {
        CheckLocalPath(Path.Combine(root, relative), directory: false);
        using var pe = new PEReader(File.OpenRead(Path.Combine(root, relative)));
        var headers = pe.PEHeaders;
        bool anyCpu = !native && headers.CoffHeader.Machine == Machine.I386 &&
            headers.CorHeader is { Flags: var flags } && (flags & (CorFlags.ILOnly | CorFlags.Requires32Bit | CorFlags.Prefers32Bit)) == CorFlags.ILOnly;
        if (headers.PEHeader is null || (!anyCpu && (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader.Magic != PEMagic.PE32Plus)))
            throw new InvalidDataException($"Not an x64 or AnyCPU publish dependency: {relative}");
    }

    private static string? RunningRoot()
    {
        string root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        return Paths.Equals(Environment.ProcessPath, Path.Combine(root, Exe)) ? root : null;
    }

    private static string ValidateInstall(WindowsIdentity identity, DirectoryPins pins)
    {
        string root = RunningRoot() ?? throw new InvalidOperationException("Launch the unpackaged SmartCloud.exe from its install directory.");
        if (identity.User is not { } user || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run the per-user updater without elevation.");
        RequireTrustedLocation(root, user, allowRemovable: true);
        pins.Add(root);
        string journal = Path.Combine(Storage(root), "active.json");
        if (Exists(journal))
            throw new InvalidOperationException($"An update transaction is still active or needs recovery. See {journal}.");
        CheckLocalPath(Path.Combine(root, Exe), directory: false);
        using var executable = PinPath(Path.Combine(root, Exe), directory: false);
        ValidateRuntime(root, staged: false);
        return root;
    }

    private static void RequireTrustedLocation(string path, SecurityIdentifier user, bool allowRemovable)
    {
        CheckLocalPath(path, directory: true);
        string volume = Path.GetPathRoot(path)!;
        var drive = new DriveInfo(volume);
        if ((!allowRemovable && drive.DriveType != DriveType.Fixed) || drive.DriveFormat != "NTFS")
            throw new IOException("Updates require an ordinary local NTFS volume.");
        if (!allowRemovable) // The handoff can execute local code; unlike the portable install, it must not be shared.
        {
            RequireTrustedWriters(path, user);
            for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                RequireTrustedWriters(parent, user, ancestor: true);
        }
    }

    // Hold each normal directory open without write/delete sharing while operating below it.
    // A plain attribute check alone is insufficient when the install inherits a shared ACL.
    private sealed class DirectoryPins : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> handles = new(Paths);

        internal void Add(string path)
        {
            if (handles.ContainsKey(path)) return;
            if (Path.GetDirectoryName(path) is { } parent) Add(parent);
            handles.Add(path, PinPath(path, directory: true));
        }

        public void Dispose()
        {
            foreach (var handle in handles.Values) handle.Dispose();
        }
    }

    private static SafeFileHandle PinPath(string path, bool directory)
    {
        const uint readDataAndAttributes = 0x81, shareRead = 1, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = OpenUpdatePath(path, readDataAndAttributes, shareRead, IntPtr.Zero, openExisting, openReparsePoint | backupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid && ReadUpdatePathAttributes(handle, 9, out var data, 8) &&
            (data.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            data.Attributes.HasFlag(FileAttributes.Directory) == directory) return handle;
        handle.Dispose();
        throw new IOException($"Unable to pin a plain update path: {path}");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle OpenUpdatePath(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadUpdatePathAttributes(SafeFileHandle handle, int infoClass, out PathAttributes result, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct PathAttributes
    {
        internal FileAttributes Attributes;
        internal uint ReparseTag;
    }

    private static void CheckLocalPath(string path, bool directory)
    {
        string? volume = Path.GetPathRoot(path);
        if (volume is null || volume.Length != 3 || !char.IsAsciiLetter(volume[0]) || volume[1] != ':' ||
            !Path.IsPathFullyQualified(path) || path.AsSpan(2).Contains(':') ||
            new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("The updater accepts only ordinary paths on local fixed or removable drives.");
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part), directory = true)
        {
            if (part[^1] is ' ' or '.') throw new IOException($"Not an ordinary Win32 path: {part}");
            var attrs = File.GetAttributes(part);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || attrs.HasFlag(FileAttributes.Directory) != directory)
                throw new IOException($"Not a plain {(directory ? "directory" : "file")}: {part}");
        }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RequireTrustedWriters(string path, SecurityIdentifier user, bool directory = true, bool ancestor = false, bool privateDirectory = false)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl(sections) : new FileInfo(path).GetAccessControl(sections);
        bool Trusted(IdentityReference? sid) => user.Equals(sid) || (!privateDirectory && (sid?.Value is
            "S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"));
        FileSystemRights write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
        // Create-only access in an ancestor (e.g. C:\) does not give control of its existing children.
        if (ancestor) write &= ~(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count == 0 || !Trusted(security.GetOwner(typeof(SecurityIdentifier))) ||
            (privateDirectory && !security.AreAccessRulesProtected) || rules.Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (privateDirectory || (rule.FileSystemRights & write) != 0) && !Trusted(rule.IdentityReference)))
            throw new IOException($"The update path does not have a trusted access list: {path}");
    }

    private static void RequirePrivate(string path, SecurityIdentifier user)
    {
        CheckLocalPath(path, directory: true);
        RequireTrustedWriters(path, user, privateDirectory: true);
    }

    private static void EnsurePrivate(string path, SecurityIdentifier user)
    {
        if (!Exists(path)) CreatePrivate(path, user);
        RequirePrivate(path, user);
    }

    private static void CreatePrivate(string path, SecurityIdentifier user)
    {
        if (Exists(path)) throw new IOException("An update directory already exists.");
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        RequirePrivate(path, user);
    }

    internal static void Install(Staged staged, string[] restoreArgs)
    {
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentNullException.ThrowIfNull(restoreArgs);
        lock (staged)
        {
            if (staged.Released || !Guid.TryParseExact(staged.Id, "N", out _) || !Hex.IsMatch(staged.InventoryHash))
                throw new InvalidOperationException("This update is not staged or has already been handed off.");
            string[] args = restoreArgs.ToArray();
            if (args.Any(arg => arg is null || arg.Contains('\0') ||
                arg.Split('=', 2)[0].Equals("--update", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Restart arguments must not contain updater activation switches.", nameof(restoreArgs));
            string commandLine = string.Join(" ", args.Select(QuoteArgument));
            if (commandLine.Length > 16000) throw new ArgumentException("The restart arguments are too long.", nameof(restoreArgs));
            using var identity = WindowsIdentity.GetCurrent();
            using var pins = new DirectoryPins();
            string root = ValidateInstall(identity, pins);
            if (!Paths.Equals(root, staged.Root)) throw new InvalidOperationException("This update belongs to a different install directory.");
            pins.Add(Storage(root));
            RequirePrivate(Storage(root), identity.User!);
            RequirePrivate(Transaction(root, staged.Id), identity.User!);
            CheckLocalPath(Next(root, staged.Id), directory: true);
            string oldExeHash;
            string installedExe = Path.Combine(root, Exe);
            using (var pin = PinPath(installedExe, directory: false))
            using (var file = File.OpenRead(installedExe))
                oldExeHash = Convert.ToHexString(SHA256.HashData(file));
            string local = Local;
            RequireTrustedLocation(local, identity.User!, allowRemovable: false);
            EnsurePrivate(Work, identity.User!);
            string job = Job(staged.Id);
            CreatePrivate(job, identity.User!);
            string script = Path.Combine(job, "worker.ps1");
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = job,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
                start.ArgumentList.Add(arg);
            start.Environment.Remove(ReadyVariable);
            start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");
            try
            {
                using (var output = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
                    writer.Write(WorkerScript);
                using var old = Process.GetCurrentProcess();
                string activation = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string proof = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string plan = JsonSerializer.Serialize(new
                {
                    staged.Id,
                    OldExeHash = oldExeHash,
                    staged.InventoryHash,
                    Root = root,
                    Sid = identity.User!.Value,
                    Pid = old.Id,
                    Born = old.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    old.SessionId,
                    Activation = activation,
                    Proof = proof,
                    Arguments = commandLine
                });
                using var launcher = Process.Start(start) ?? throw new IOException("Unable to start the update worker.");
                try
                {
                    Task<string> errors = launcher.StandardError.ReadToEndAsync();
                    launcher.StandardInput.WriteLine(plan);
                    launcher.StandardInput.Flush();
                    string? reply = launcher.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                    if (reply != $"READY {activation}")
                        throw new IOException(reply is { Length: > 0 } ? reply :
                            (errors.IsCompletedSuccessfully && errors.Result.Length > 0 ? errors.Result.Trim() : "The update worker declined the handoff."));
                    launcher.StandardInput.WriteLine($"GO {activation}");
                    launcher.StandardInput.Flush();
                    staged.Released = true;
                }
                catch
                {
                    try { launcher.StandardInput.Close(); }
                    catch (IOException) { }
                    try { if (!launcher.WaitForExit(1500)) { launcher.Kill(); launcher.WaitForExit(2000); } }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    throw;
                }
            }
            catch
            {
                DiscardCreated(job, ["worker.ps1"]);
                throw;
            }
        }
    }

    private static string QuoteArgument(string arg)
    {
        // Windows argv quoting: double backslashes before quotes or the closing quote only.
        var result = new StringBuilder(arg.Length + 2).Append('"');
        int slashes = 0;
        foreach (char character in arg)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? 2 * slashes + 1 : slashes).Append(character);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }

    internal static void ConfirmStartup()
    {
        string? token = Environment.GetEnvironmentVariable(ReadyVariable);
        if (token is null) return;
        Environment.SetEnvironmentVariable(ReadyVariable, null);
        if (token.Length != 97 || token[32] != ':' || !Guid.TryParseExact(token[..32], "N", out _) ||
            !Hex.IsMatch(token[33..]) || RunningRoot() is not { } root) return;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
            RequireTrustedLocation(root, user, allowRemovable: true);
            using var pins = new DirectoryPins();
            pins.Add(root);
            string storage = Storage(root);
            pins.Add(storage);
            RequirePrivate(storage, user);
            string journal = Path.Combine(storage, "active.json");
            CheckLocalPath(journal, directory: false);
            RequireTrustedWriters(journal, user, directory: false);
            using (var stateFile = File.OpenRead(journal))
            {
                if (stateFile.Length > (32 << 10)) return;
                using var state = JsonDocument.Parse(stateFile);
                if (state.RootElement.GetProperty("Id").GetString() != token[..32] ||
                    state.RootElement.GetProperty("Phase").GetString() != "AwaitingHealth" ||
                    !Paths.Equals(state.RootElement.GetProperty("Install").GetString(), root)) return;
            }
            using var pipe = new NamedPipeClientStream(".", ReadyPipe + token[..32], PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(1000);
            pipe.Write(Encoding.ASCII.GetBytes(token[33..]));
        }
        catch (IOException) { }
        catch (TimeoutException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
    }

    private static void DiscardVerifiedStage(string root, string id, string expectedHash)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return;
        string target = Next(root, id);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            CheckLocalPath(root, directory: true);
            using var pins = new DirectoryPins();
            pins.Add(Storage(root));
            RequirePrivate(Storage(root), identity.User!);
            RequirePrivate(Transaction(root, id), identity.User!);
            string inventory = Path.Combine(target, Inventory);
            CheckLocalPath(inventory, directory: false);
            if (new FileInfo(inventory).Length > (2 << 20)) return;
            byte[] content = File.ReadAllBytes(inventory);
            if (Convert.ToHexString(SHA256.HashData(content)) != expectedHash) return;
            var entries = Encoding.ASCII.GetString(content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var created = new List<string>(entries.Length + 1);
            var buffer = new byte[64 * 1024];
            foreach (string entry in entries)
            {
                int split = entry.IndexOf(' ');
                string relative = entry[(split + 1)..];
                bool directory = split == 1;
                if (split < 1 || !relative.Split('\\').All(IsSafeName)) return;
                string path = Path.Combine(target, relative);
                CheckLocalPath(path, directory);
                if (!directory)
                {
                    using var stream = File.OpenRead(path);
                    if (stream.Length > MaxEntry || !Convert.ToHexString(Hash(stream, buffer, default)).Equals(entry[..split], StringComparison.Ordinal)) return;
                }
                created.Add(relative);
            }
            created.Add(Inventory);
            DiscardCreated(target, created);
            DiscardCreated(Transaction(root, id), []);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DiscardCreated(string root, List<string> created)
    {
        // No recursive delete: unexpected additions keep their containing folder, and no reparse point is followed.
        try { CheckLocalPath(root, directory: true); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        for (int i = created.Count - 1; i >= 0; --i)
        {
            string path = Path.Combine(root, created[i]);
            try
            {
                bool directory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                CheckLocalPath(path, directory);
                if (directory) Directory.Delete(path);
                else File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try { Directory.Delete(root); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
