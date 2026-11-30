namespace SmartCloud.Desktop;

internal static partial class DesktopUpdate
{
    // Embedded so the worker is from the running app, never from the downloaded payload.
    private const string WorkerScript = """
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version 3

        # The signed-in user's install may inherit a shared ACL. Pin directories against replacement,
        # and verify and rename files through the same no-follow handle, not through a second pathname lookup.
        $nativeSource = @'
        using System;
        using System.ComponentModel;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Security.Cryptography;
        using System.Text;
        using Microsoft.Win32.SafeHandles;

        public static class SmartCloudUpdateNative
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
                uint disposition, uint flags, IntPtr template);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out ulong attributesAndTag, uint size);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] info, uint size);

            public static SafeFileHandle Hold(string path, bool directory, bool deleteAccess)
            {
                uint access = (directory ? 0x81U : 0x80000000U) | (deleteAccess ? 0x10000U : 0U);
                // Allow writes to children of pinned directories, but never share delete/rename.
                var handle = CreateFile(path, access, directory ? 3U : 1U, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException("Unable to open " + path, new Win32Exception(error));
                }
                ulong attr;
                if (GetFileInformationByHandleEx(handle, 9, out attr, 8) && (attr & 0x440) == 0 &&
                    ((attr & 0x10) != 0) == directory) return handle;
                handle.Dispose();
                throw new IOException("Not a plain update path: " + path);
            }

            public static string HashFile(string path)
            {
                using (var handle = Hold(path, false, false))
                using (var stream = new FileStream(handle, FileAccess.Read)) return Hash(stream);
            }

            private static string Hash(Stream stream)
            {
                if (stream.Length > (256L << 20)) throw new IOException("An update file exceeds the file size limit.");
                using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }

            public static void Move(string from, string to, string hash)
            {
                using (var handle = Hold(from, false, true))
                using (var stream = new FileStream(handle, FileAccess.Read))
                {
                    if (Hash(stream) != hash) throw new IOException("Update content changed: " + from);
                    byte[] name = Encoding.Unicode.GetBytes(to);
                    // FILE_RENAME_INFO: no replacement, null RootDirectory, then UTF-16 byte count and path.
                    int offset = IntPtr.Size * 2;
                    byte[] info = new byte[offset + 4 + name.Length + 2];
                    Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, info, offset, 4);
                    Buffer.BlockCopy(name, 0, info, offset + 4, name.Length);
                    if (!SetFileInformationByHandle(handle, 3, info, (uint)info.Length))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to move update file: " + from);
                }
            }

            public static void RemoveEmptyDirectory(SafeFileHandle handle)
            {
                // FILE_DISPOSITION_INFO will never remove a directory with entries.
                if (!SetFileInformationByHandle(handle, 4, new byte[] { 1 }, 1))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 145) throw new Win32Exception(error);
                }
            }
        }
        '@

        function PinDirectory([string] $path) {
            if ($pins.ContainsKey($path)) { return }
            $parent = [IO.Path]::GetDirectoryName($path)
            if ($parent) { PinDirectory $parent }
            $pins.Add($path, [SmartCloudUpdateNative]::Hold($path, $true, $false))
        }

        function Location([string] $path, [bool] $allowRemovable) {
            if ($path -notmatch '\A[A-Za-z]:\\[^/:]*\z' -or [IO.Path]::GetFullPath($path) -cne $path -or
                ($path.Length -gt 3 -and $path.EndsWith('\'))) { throw 'Not an ordinary drive-letter path.' }
            $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path))
            if ($drive.DriveFormat -ne 'NTFS' -or ($drive.DriveType -ne 'Fixed' -and
                (-not $allowRemovable -or $drive.DriveType -ne 'Removable'))) { throw 'The update path must be on local NTFS.' }
            Plain $path $true
        }

        function Private([string] $path, [bool] $directory, [bool] $protected = $true) {
            Plain $path $directory
            $sections = [Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access
            $acl = if ($directory) { [IO.Directory]::GetAccessControl($path, $sections) }
                   else { [IO.File]::GetAccessControl($path, $sections) }
            $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
            if ($rules.Count -eq 0 -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $sid.Value -or
                ($protected -and -not $acl.AreAccessRulesProtected)) { throw "Untrusted update path: $path" }
            foreach ($rule in $rules) {
                if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -ne $sid.Value) {
                    throw "Untrusted access on private update path: $path"
                }
            }
        }

        function Target([string] $path, [bool] $directory) {
            Plain $path $directory
            # A link-free short alias can otherwise identify a different user's file than the package path.
            $name = [IO.Path]::GetFileName($path)
            foreach ($candidate in [IO.Directory]::EnumerateFileSystemEntries([IO.Path]::GetDirectoryName($path), $name)) {
                if ([string]::Equals([IO.Path]::GetFileName($candidate), $name, [StringComparison]::OrdinalIgnoreCase)) { return $candidate }
            }
            throw "Refusing to update an aliased path: $path"
        }

        function NewPrivateDirectory([string] $path) {
            if (Exists $path) { throw "Update directory already exists: $path" }
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetOwner($sid)
            $acl.SetAccessRuleProtection($true, $false)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl',
                'ContainerInherit, ObjectInherit', 'None', 'Allow'))
            $null = [IO.Directory]::CreateDirectory($path, $acl)
        }
        function Exists([string] $path) {
            try { $null = [IO.File]::GetAttributes($path); return $true }
            catch {
                $errorCause = $_.Exception.GetBaseException()
                if ($errorCause -is [IO.FileNotFoundException] -or $errorCause -is [IO.DirectoryNotFoundException]) { return $false }
                throw
            }
        }

        function Plain([string] $path, [bool] $directory) {
            do {
                $attributes = [IO.File]::GetAttributes($path)
                if ($path.EndsWith(' ') -or $path.EndsWith('.') -or
                    ($attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Device)) -or
                    [bool]($attributes -band [IO.FileAttributes]::Directory) -ne $directory) {
                    throw "Not an ordinary update path: $path"
                }
                $directory = $true
                $path = [IO.Path]::GetDirectoryName($path)
            } while (-not [string]::IsNullOrEmpty($path))
        }

        function Walk([string] $directory) {
            Plain $directory $true
            $prefix = $directory + '\'
            $pending = [Collections.Generic.Stack[string]]::new()
            $pending.Push($directory)
            $count = 0
            while ($pending.Count -gt 0) {
                foreach ($path in [IO.Directory]::EnumerateFileSystemEntries($pending.Pop())) {
                    if (++$count -gt 4097 -or $path.Length -ge 248) { throw 'Update tree exceeds path limits.' }
                    $attr = [IO.File]::GetAttributes($path)
                    if ($attr -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Device)) {
                        throw "The update tree contains a link or special file: $path"
                    }
                    $isDir = [bool]($attr -band [IO.FileAttributes]::Directory)
                    if ($isDir) { $pending.Push($path) }
                    [pscustomobject]@{ Path = $path; Name = $path.Substring($prefix.Length); Dir = $isDir; Hash = '' }
                }
            }
        }

        function VerifyTree([string] $directory, [string] $expectedHash) {
            $marker = [IO.Path]::Combine($directory, '.smartcloud-update-inventory')
            Private $marker $false $false
            if ([IO.FileInfo]::new($marker).Length -gt 2MB -or [SmartCloudUpdateNative]::HashFile($marker) -cne $expectedHash) {
                throw 'The update inventory does not match.'
            }
            $declared = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
            foreach ($line in [IO.File]::ReadLines($marker, [Text.Encoding]::ASCII)) {
                $split = $line.IndexOf(' ')
                if ($split -lt 1 -or $declared.Count -ge 4096) { throw 'Invalid update inventory.' }
                $declared.Add($line.Substring($split + 1), $line.Substring(0, $split))
            }
            $nodes = @(Walk $directory)
            if ($nodes.Count -ne $declared.Count + 1) { throw 'The update directory contains untracked or missing content.' }
            foreach ($node in $nodes) {
                if ($node.Path -ceq $marker) { continue }
                Private $node.Path $node.Dir $false
                if (-not $declared.ContainsKey($node.Name) -or
                    ($node.Dir -and $declared[$node.Name] -cne 'D') -or
                    (-not $node.Dir -and ([IO.FileInfo]::new($node.Path).Length -gt 256MB -or
                        [SmartCloudUpdateNative]::HashFile($node.Path) -cne $declared[$node.Name]))) {
                    throw "Modified or untracked update content: $($node.Name)"
                }
                $node.Hash = $declared[$node.Name]
            }
            return ($nodes | Where-Object { $_.Path -cne $marker })
        }

        function RemoveStage {
            # Only verified entries remaining in the private stage; preserve anything unexpected.
            foreach ($node in ($nodes | Sort-Object { $_.Path.Length } -Descending)) {
                if (-not (Exists $node.Path)) { continue }
                Private $node.Path $node.Dir $false
                if ($node.Dir) { [IO.Directory]::Delete($node.Path, $false) }
                elseif ([SmartCloudUpdateNative]::HashFile($node.Path) -ceq $node.Hash) { [IO.File]::Delete($node.Path) }
                else { throw "Stage changed: $($node.Path)" }
            }
            $marker = [IO.Path]::Combine($stage, '.smartcloud-update-inventory')
            Private $marker $false $false
            if ([SmartCloudUpdateNative]::HashFile($marker) -cne $plan.InventoryHash) { throw 'Stage inventory changed.' }
            [IO.File]::Delete($marker)
            [IO.Directory]::Delete($stage, $false)
        }

        function WriteRecord([string] $path, $fields) {
            $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $fields -Compress -Depth 4))
            $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
            finally { $stream.Dispose() }
        }

        function SaveState([string] $phase, [string] $detail = '') {
            $fields = [ordered]@{ Id = $id; Phase = $phase; Install = $root; Stage = $stage; Backup = $backup; Plan = $recovery; Detail = $detail }
            $temp = [IO.Path]::Combine($transaction, "$([Guid]::NewGuid().ToString('N')).tmp")
            WriteRecord $temp $fields
            try {
                if (Exists $journal) {
                    Private $journal $false $false
                    [IO.File]::Replace($temp, $journal, [System.Management.Automation.Language.NullString]::Value)
                } else { [IO.File]::Move($temp, $journal) }
            } finally {
                if (Exists $temp) { [IO.File]::Delete($temp) }
            }
        }

        function Finish([string] $phase, [string] $detail = '') {
            SaveState $phase $detail
            [IO.File]::Move($journal, [IO.Path]::Combine($transaction, 'result.json'))
        }

        function NewChanges {
            $prefix = $root.TrimEnd('\') + '\'
            foreach ($node in ($nodes | Sort-Object { $_.Name -ieq 'SmartCloud.exe' }, { $_.Name.Length })) {
                $destination = [IO.Path]::Combine($root, $node.Name)
                $before = ''
                if (Exists $destination) {
                    $destination = Target $destination $node.Dir
                    if ($node.Dir) { PinDirectory $destination; continue }
                    $before = [SmartCloudUpdateNative]::HashFile($destination)
                    if ($node.Name -ieq 'SmartCloud.exe' -and $before -cne $plan.OldExeHash) {
                        throw 'The installed executable changed before replacement.'
                    }
                    if ($before -ceq $node.Hash) { continue }
                }
                [pscustomobject]@{ Name = $node.Name; Target = $destination.Substring($prefix.Length); Dir = $node.Dir;
                    Before = $before; After = $node.Hash; OldMoved = $false; NewMoved = $false }
            }
        }

        function SwitchFile($change) {
            $destination = [IO.Path]::Combine($root, $change.Target)
            if ($change.Dir) {
                NewPrivateDirectory $destination
                $handle = [SmartCloudUpdateNative]::Hold($destination, $true, $true)
                try { Private $destination $true }
                catch { $handle.Dispose(); throw }
                $pins.Add($destination, $handle)
                $change.NewMoved = $true
                return
            }
            if ($change.Before) {
                $null = Target $destination $false
                $saved = [IO.Path]::Combine($backup, $change.Target)
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved))
                Plain ([IO.Path]::GetDirectoryName($saved)) $true
                [SmartCloudUpdateNative]::Move($destination, $saved, $change.Before)
                $change.OldMoved = $true
            }
            [SmartCloudUpdateNative]::Move([IO.Path]::Combine($stage, $change.Name), $destination, $change.After)
            $change.NewMoved = $true
        }

        function RestoreFiles {
            $errors = [Collections.Generic.List[string]]::new()
            for ($i = $changes.Count - 1; $i -ge 0; --$i) {
                $change = $changes[$i]
                $destination = [IO.Path]::Combine($root, $change.Target)
                try {
                    if ($change.Dir) {
                        if ($change.NewMoved) {
                            [SmartCloudUpdateNative]::RemoveEmptyDirectory($pins[$destination])
                            $pins[$destination].Dispose()
                            $null = $pins.Remove($destination)
                        }
                        continue
                    }
                    if ($change.NewMoved) {
                        $null = Target $destination $false
                        [SmartCloudUpdateNative]::Move($destination, [IO.Path]::Combine($stage, $change.Name), $change.After)
                    }
                    if ($change.OldMoved) {
                        [SmartCloudUpdateNative]::Move([IO.Path]::Combine($backup, $change.Target), $destination, $change.Before)
                    }
                } catch { $errors.Add($_.Exception.GetBaseException().Message) }
            }
            if ($errors.Count -gt 0) { throw ($errors -join '; ') }
        }

        function RestoreAccessRules {
            # The payload stays private until healthy, then each replacement gets its previous DACL.
            $access = [Security.AccessControl.AccessControlSections]::Access
            foreach ($change in $changes) {
                if (-not $change.OldMoved) { continue }
                $saved = [IO.Path]::Combine($backup, $change.Target)
                Plain $saved $false
                $binary = [IO.File]::GetAccessControl($saved, $access).GetSecurityDescriptorBinaryForm()
                $acl = [Security.AccessControl.FileSecurity]::new()
                $acl.SetSecurityDescriptorBinaryForm($binary, $access)
                [IO.File]::SetAccessControl([IO.Path]::Combine($root, $change.Target), $acl)
            }
        }

        function Launch([bool] $expectReady) {
            $expected = if ($expectReady) { $newExeHash } else { $plan.OldExeHash }
            $exePin = [SmartCloudUpdateNative]::Hold($installedExe, $false, $false)
            try {
                if ([SmartCloudUpdateNative]::HashFile($installedExe) -cne $expected) { throw 'Refusing to start an unrecognized executable.' }
                $info = [Diagnostics.ProcessStartInfo]::new($installedExe)
                $info.Arguments = $plan.Arguments
                $info.WorkingDirectory = $root
                $info.UseShellExecute = $false
                $info.EnvironmentVariables.Remove('SMARTCLOUD_UPDATE_READY')
                if ($expectReady) { $info.EnvironmentVariables['SMARTCLOUD_UPDATE_READY'] = "${id}:$($plan.Proof)" }
                $process = [Diagnostics.Process]::Start($info)
                if ($null -eq $process) { throw 'Unable to restart SmartCloud.' }
                return $process
            } finally { $exePin.Dispose() }
        }

        function AwaitIo($operation, $process, $clock) {
            while (-not $operation.AsyncWaitHandle.WaitOne(150)) {
                if ($process.HasExited -or $clock.ElapsedMilliseconds -ge 60000) { throw 'SmartCloud did not confirm startup in time.' }
            }
        }

        function ConfirmHealth($server, $process) {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $connect = $server.BeginWaitForConnection($null, $null)
            AwaitIo $connect $process $clock
            $server.EndWaitForConnection($connect)
            $buffer = New-Object byte[] 64
            for ($offset = 0; $offset -lt $buffer.Length;) {
                $pendingRead = $server.BeginRead($buffer, $offset, $buffer.Length - $offset, $null, $null)
                AwaitIo $pendingRead $process $clock
                $read = $server.EndRead($pendingRead)
                if ($read -eq 0) { throw 'SmartCloud did not provide a complete health proof.' }
                $offset += $read
            }
            if ([Text.Encoding]::ASCII.GetString($buffer) -cne $plan.Proof -or $process.WaitForExit(1000)) {
                throw 'SmartCloud failed the startup health check.'
            }
        }

        $lock = $null
        $old = $null
        $new = $null
        $pipe = $null
        $activated = $false
        $exited = $false
        $switching = $false
        $nodes = @()
        $changes = @()
        $pins = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
        $launchPins = [Collections.Generic.List[object]]::new()
        $committed = $false
        try {
            $line = [Console]::ReadLine()
            if ([string]::IsNullOrEmpty($line) -or $line.Length -gt 110000) { throw 'Missing update handoff.' }
            $plan = ConvertFrom-Json -InputObject $line
            if ($plan.Id -cnotmatch '\A[0-9a-f]{32}\z' -or $plan.InventoryHash -cnotmatch '\A[0-9A-F]{64}\z' -or
                $plan.OldExeHash -cnotmatch '\A[0-9A-F]{64}\z' -or $plan.Root -isnot [string] -or
                $plan.Activation -cnotmatch '\A[0-9A-F]{64}\z' -or $plan.Proof -cnotmatch '\A[0-9A-F]{64}\z' -or
                $plan.Arguments -isnot [string] -or $plan.Arguments.Length -gt 16000) { throw 'Invalid update handoff.' }
            $id = $plan.Id
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            try {
                $sid = $identity.User
                if ($sid.Value -cne $plan.Sid) { throw 'The worker and the app must run as the same user.' }
                $principal = [Security.Principal.WindowsPrincipal]::new($identity)
                if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Elevated update workers are not allowed.' }
            } finally { $identity.Dispose() }
            $local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
            $work = [IO.Path]::Combine($local, 'SmartCloud.Update')
            if (-not [string]::Equals([IO.Path]::Combine($work, $id), $PSScriptRoot, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Invalid private worker directory.'
            }
            Location $local $false
            Private $work $true
            Private $PSScriptRoot $true
            # Compile only the embedded native shim, inside the protected handoff directory.
            $temp = $env:TEMP
            $tmp = $env:TMP
            try { $env:TEMP = $PSScriptRoot; $env:TMP = $PSScriptRoot; Add-Type -TypeDefinition $nativeSource }
            finally { $env:TEMP = $temp; $env:TMP = $tmp }

            $root = $plan.Root
            Location $root $true
            $storage = [IO.Path]::Combine($root, '.smartcloud-update')
            $transaction = [IO.Path]::Combine($storage, $id)
            $stage = [IO.Path]::Combine($transaction, 'new')
            $backup = [IO.Path]::Combine($transaction, 'old')
            $recovery = [IO.Path]::Combine($transaction, 'plan.json')
            $journal = [IO.Path]::Combine($storage, 'active.json')
            $installedExe = [IO.Path]::Combine($root, 'SmartCloud.exe')
            PinDirectory $transaction
            Private $storage $true
            Private $transaction $true
            Private $stage $true $false
            $lockPath = [IO.Path]::Combine($storage, 'handoff.lock')
            if (Exists $lockPath) { Private $lockPath $false $false }
            $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            if ((Exists $journal) -or (Exists $backup) -or (Exists $recovery) -or (Exists ([IO.Path]::Combine($transaction, 'result.json')))) {
                throw 'An update transaction is already present.'
            }
            $old = [Diagnostics.Process]::GetProcessById([int]$plan.Pid)
            $null = $old.Handle  # Retain the exact process object across exit; do not wait on a reusable PID.
            if ($old.StartTime.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture) -cne $plan.Born -or
                $old.SessionId -ne $plan.SessionId -or $old.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId -or
                -not [string]::Equals($old.MainModule.FileName, $installedExe, [StringComparison]::OrdinalIgnoreCase) -or
                [SmartCloudUpdateNative]::HashFile($installedExe) -cne $plan.OldExeHash) {
                throw 'The update was not activated by the installed app, or the executable changed.'
            }
            [Console]::WriteLine("READY $($plan.Activation)")
            if ([Console]::ReadLine() -cne "GO $($plan.Activation)") { return }
            $activated = $true
            SaveState 'WaitingForExit'
            if (-not $old.WaitForExit(60000)) { throw 'SmartCloud did not exit; the install was not changed.' }
            $exited = $true

            $nodes = @(VerifyTree $stage $plan.InventoryHash)
            if ([SmartCloudUpdateNative]::HashFile($installedExe) -cne $plan.OldExeHash) { throw 'The installed executable changed before replacement.' }
            $exe = @($nodes | Where-Object { -not $_.Dir -and $_.Name -ieq 'SmartCloud.exe' })
            if ($exe.Count -ne 1) { throw 'The stage does not contain SmartCloud.exe.' }
            $newExeHash = $exe[0].Hash
            $changes = @(NewChanges)
            # Relative paths and both hashes let recovery identify untouched, moved and switched files.
            WriteRecord $recovery $changes

            $security = [IO.Pipes.PipeSecurity]::new()
            $security.SetOwner($sid)
            $security.SetAccessRuleProtection($true, $false)
            $security.AddAccessRule([IO.Pipes.PipeAccessRule]::new($sid, [IO.Pipes.PipeAccessRights]::FullControl,
                [Security.AccessControl.AccessControlType]::Allow))
            $pipe = [IO.Pipes.NamedPipeServerStream]::new("SmartCloud.Update.$id", [IO.Pipes.PipeDirection]::In, 1,
                [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous, 0, 0, $security)

            SaveState 'SwitchingFiles'
            $switching = $true
            foreach ($change in $changes) { SwitchFile $change }
            # Keep shared destinations stable through startup, just as the private stage was before switching.
            foreach ($node in $nodes) {
                if ($node.Dir) { continue }
                $path = Target ([IO.Path]::Combine($root, $node.Name)) $false
                $launchPins.Add([SmartCloudUpdateNative]::Hold($path, $false, $false))
                if ([SmartCloudUpdateNative]::HashFile($path) -cne $node.Hash) { throw "Installed content changed: $path" }
            }
            SaveState 'AwaitingHealth'
            $new = Launch $true
            ConfirmHealth $pipe $new
            SaveState 'Committed'
            $committed = $true

            # Retain originals only for replaced files. A payload path alone does not establish previous ownership.
            $detail = ''
            try { RestoreAccessRules }
            catch { $detail = "One or more replacement files retained private permissions: $($_.Exception.GetBaseException().Message)" }
            try { RemoveStage }
            catch { $detail += " Stage preserved: $($_.Exception.GetBaseException().Message)" }
            Finish 'Committed' $detail
        } catch {
            $reason = $_.Exception.GetBaseException().Message
            if (-not $activated) { [Console]::WriteLine("ERROR $reason"); return }
            if ($committed) {
                try { Finish 'Committed' $reason } catch { }
                return
            }
            try {
                if ($null -ne $new -and -not $new.HasExited) {
                    $new.Kill()
                    if (-not $new.WaitForExit(10000)) { throw 'The unconfirmed process did not exit; the backup was preserved.' }
                }
                foreach ($handle in $launchPins) { $handle.Dispose() }
                $launchPins.Clear()
                if ($switching) {
                    try { SaveState 'RestoringFiles' $reason } catch { }
                    RestoreFiles
                }
                if ($exited) {
                    try { (Launch $false).Dispose() }
                    catch { $reason += " Old version restored but not restarted: $($_.Exception.GetBaseException().Message)" }
                }
                if ($nodes.Count -gt 0) {
                    try { RemoveStage }
                    catch { $reason += " Stage preserved: $($_.Exception.GetBaseException().Message)" }
                }
                if ($switching) { Finish 'RolledBack' $reason }
                else { Finish 'Canceled' $reason }
            } catch {
                try { SaveState 'RecoveryRequired' "$reason / $($_.Exception.GetBaseException().Message)" } catch { }
            }
        } finally {
            foreach ($handle in @($pipe, $new, $old, $lock)) { if ($null -ne $handle) { $handle.Dispose() } }
            foreach ($handle in $launchPins) { $handle.Dispose() }
            foreach ($handle in $pins.Values) { $handle.Dispose() }
        }
        """;
}
