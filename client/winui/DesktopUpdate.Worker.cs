namespace SmartCloud.Desktop;

internal static partial class DesktopUpdate
{
    // Embedded so the worker is from the running app, never from the downloaded payload.
    private const string WorkerScript = """
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version 3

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
                if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    [bool]($attributes -band [IO.FileAttributes]::Directory) -ne $directory) {
                    throw "Not an ordinary update path: $path"
                }
                $directory = $true
                $path = [IO.Path]::GetDirectoryName($path)
            } while (-not [string]::IsNullOrEmpty($path))
        }

        function HashFile([string] $path) {
            $stream = [IO.File]::OpenRead($path)
            try {
                $sha = [Security.Cryptography.SHA256]::Create()
                try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
                finally { $sha.Dispose() }
            } finally { $stream.Dispose() }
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
                    [pscustomobject]@{ Path = $path; Name = $path.Substring($prefix.Length); Dir = $isDir }
                }
            }
        }

        function VerifyTree([string] $directory, [string] $expectedHash) {
            $marker = [IO.Path]::Combine($directory, '.smartcloud-update-inventory')
            Plain $marker $false
            if ([IO.FileInfo]::new($marker).Length -gt 2MB -or (HashFile $marker) -cne $expectedHash) {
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
                if (-not $declared.ContainsKey($node.Name) -or
                    ($node.Dir -and $declared[$node.Name] -cne 'D') -or
                    (-not $node.Dir -and ([IO.FileInfo]::new($node.Path).Length -gt 256MB -or
                        (HashFile $node.Path) -cne $declared[$node.Name]))) {
                    throw "Modified or untracked update content: $($node.Name)"
                }
            }
            return $nodes
        }

        function RemoveOwned([string] $directory, [string] $expectedHash) {
            $nodes = @(VerifyTree $directory $expectedHash)
            # Only verified, enumerated entries; never recursively delete or interpret inventory paths as targets.
            foreach ($node in ($nodes | Sort-Object { $_.Path.Length } -Descending)) {
                Plain $node.Path $node.Dir
                if ($node.Dir) { [IO.Directory]::Delete($node.Path, $false) }
                else { [IO.File]::Delete($node.Path) }
            }
            [IO.Directory]::Delete($directory, $false)
        }

        function SaveState([string] $phase, [string] $detail = '') {
            $fields = [ordered]@{ Id = $id; Phase = $phase; Install = $root; Stage = $stage; Backup = $backup; Detail = $detail }
            $bytes = [Text.Encoding]::UTF8.GetBytes(($fields | ConvertTo-Json -Compress))
            $temp = [IO.Path]::Combine($work, "journal-$id-$([Guid]::NewGuid().ToString('N')).tmp")
            $stream = [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try {
                try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
                finally { $stream.Dispose() }
                if (Exists $journal) {
                    [IO.File]::Replace($temp, $journal, [System.Management.Automation.Language.NullString]::Value)
                } else { [IO.File]::Move($temp, $journal) }
            } finally {
                if (Exists $temp) { [IO.File]::Delete($temp) }
            }
        }

        function Finish([string] $phase, [string] $detail = '') {
            SaveState $phase $detail
            [IO.File]::Move($journal, [IO.Path]::Combine($PSScriptRoot, 'result.json'))
        }

        function MoveSibling([string] $from, [string] $to) {
            if ([IO.Path]::GetDirectoryName($from) -ine $programs -or [IO.Path]::GetDirectoryName($to) -ine $programs) {
                throw 'Update renames must stay within the managed Programs directory.'
            }
            for ($attempt = 0; $attempt -lt 20; $attempt++) {
                Plain $from $true
                if (Exists $to) { throw "Update destination already exists: $to" }
                try { [IO.Directory]::Move($from, $to); return }
                catch {
                    if ($attempt -eq 19 -or $_.Exception.GetBaseException() -isnot [IO.IOException]) { throw }
                    [Threading.Thread]::Sleep(250)
                }
            }
        }

        function Launch([bool] $expectReady) {
            Plain $installedExe $false
            if (-not $expectReady -and (HashFile $installedExe) -cne $oldExeHash) { throw 'Refusing to restart an unrecognized executable.' }
            $info = [Diagnostics.ProcessStartInfo]::new($installedExe)
            $info.Arguments = $plan.Arguments
            $info.WorkingDirectory = $root
            $info.UseShellExecute = $false
            $info.EnvironmentVariables.Remove('SMARTCLOUD_UPDATE_READY')
            if ($expectReady) { $info.EnvironmentVariables['SMARTCLOUD_UPDATE_READY'] = "${id}:$($plan.Proof)" }
            $process = [Diagnostics.Process]::Start($info)
            if ($null -eq $process) { throw 'Unable to restart SmartCloud.' }
            return $process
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
        $oldMoved = $false
        $newMoved = $false
        $committed = $false
        try {
            $line = [Console]::ReadLine()
            if ([string]::IsNullOrEmpty($line) -or $line.Length -gt 110000) { throw 'Missing update handoff.' }
            $plan = ConvertFrom-Json -InputObject $line
            if ($plan.Id -cnotmatch '\A[0-9a-f]{32}\z' -or $plan.InventoryHash -cnotmatch '\A[0-9A-F]{64}\z' -or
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
            $programs = [IO.Path]::Combine($local, 'Programs')
            $root = [IO.Path]::Combine($programs, 'SmartCloud')
            $stage = [IO.Path]::Combine($programs, "SmartCloud.stage-$id")
            $backup = [IO.Path]::Combine($programs, "SmartCloud.backup-$id")
            $work = [IO.Path]::Combine($local, 'SmartCloud.Update')
            if ([IO.Path]::Combine($work, $id) -ine $PSScriptRoot -or
                [IO.Path]::GetPathRoot($programs) -ine [IO.Path]::GetPathRoot($work)) { throw 'Invalid worker directory or volume.' }
            $journal = [IO.Path]::Combine($work, 'active.json')
            $installedExe = [IO.Path]::Combine($root, 'SmartCloud.exe')
            Plain $PSScriptRoot $true
            Plain $stage $true
            Plain $installedExe $false
            $lockPath = [IO.Path]::Combine($work, 'handoff.lock')
            if (Exists $lockPath) { Plain $lockPath $false }
            $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            if ((Exists $journal) -or (Exists $backup)) { throw 'An update transaction is already present.' }
            $old = [Diagnostics.Process]::GetProcessById([int]$plan.Pid)
            $null = $old.Handle  # Retain the exact process object across exit; do not wait on a reusable PID.
            if ($old.StartTime.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture) -cne $plan.Born -or
                $old.SessionId -ne $plan.SessionId -or $old.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId -or
                $old.MainModule.FileName -ine $installedExe) { throw 'The update was not activated by the installed app.' }
            $oldExeHash = HashFile $installedExe
            SaveState 'WaitingForExit'
            [Console]::WriteLine("READY $($plan.Activation)")
            if ([Console]::ReadLine() -cne "GO $($plan.Activation)") {
                Finish 'Canceled' 'No install activation was received.'
                return
            }
            $activated = $true
            if (-not $old.WaitForExit(60000)) { throw 'SmartCloud did not exit; the install was not changed.' }
            $exited = $true

            $null = @(VerifyTree $stage $plan.InventoryHash)
            $null = @(Walk $root)
            if ((HashFile $installedExe) -cne $oldExeHash) { throw 'The installed executable changed before replacement.' }
            $oldManifestHash = ''
            $known = [IO.Path]::Combine($work, 'installed.sha256')
            if (Exists $known) {
                Plain $known $false
                if ([IO.FileInfo]::new($known).Length -eq 64) { $oldManifestHash = [IO.File]::ReadAllText($known) }
            }
            $security = [IO.Pipes.PipeSecurity]::new()
            $security.SetOwner($sid)
            $security.SetAccessRuleProtection($true, $false)
            $security.AddAccessRule([IO.Pipes.PipeAccessRule]::new($sid, [IO.Pipes.PipeAccessRights]::FullControl,
                [Security.AccessControl.AccessControlType]::Allow))
            $pipe = [IO.Pipes.NamedPipeServerStream]::new("SmartCloud.Update.$id", [IO.Pipes.PipeDirection]::In, 1,
                [IO.Pipes.PipeTransmissionMode]::Byte, [IO.Pipes.PipeOptions]::Asynchronous, 0, 0, $security)

            SaveState 'MovingOld'
            MoveSibling $root $backup
            $oldMoved = $true
            SaveState 'MovingNew'
            MoveSibling $stage $root
            $newMoved = $true
            SaveState 'AwaitingHealth'
            $new = Launch $true
            ConfirmHealth $pipe $new
            SaveState 'Committed'
            $committed = $true

            # Record the inventory trust anchor outside the app tree. A crash before this can only retain a backup.
            $knownTemp = [IO.Path]::Combine($PSScriptRoot, 'inventory.sha256')
            [IO.File]::WriteAllText($knownTemp, $plan.InventoryHash, [Text.Encoding]::ASCII)
            if (Exists $known) { [IO.File]::Replace($knownTemp, $known, [System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($knownTemp, $known) }
            if ($oldManifestHash -cnotmatch '\A[0-9A-F]{64}\z') {
                Finish 'CommittedBackupRetained' 'The previous installation was not enrolled by the updater.'
            } else {
                try { RemoveOwned $backup $oldManifestHash }
                catch { Finish 'CommittedBackupRetained' $_.Exception.GetBaseException().Message; return }
                Finish 'Committed'
            }
        } catch {
            $reason = $_.Exception.GetBaseException().Message
            if (-not $activated) { [Console]::WriteLine("ERROR $reason"); return }
            if ($committed) {
                try { Finish 'CommittedBackupRetained' $reason } catch { }
                return
            }
            try {
                if ($null -ne $new -and -not $new.HasExited) {
                    $new.Kill()
                    if (-not $new.WaitForExit(10000)) { throw 'The unconfirmed process did not exit; the backup was preserved.' }
                }
                if ($newMoved) {
                    try { SaveState 'MovingUnconfirmedAside' $reason } catch { }
                    MoveSibling $root $stage
                }
                if ($oldMoved) {
                    try { SaveState 'RestoringOld' $reason } catch { }
                    MoveSibling $backup $root
                }
                if ($exited) {
                    try { (Launch $false).Dispose() }
                    catch { $reason += " Old version restored but not restarted: $($_.Exception.GetBaseException().Message)" }
                }
                try { RemoveOwned $stage $plan.InventoryHash }
                catch { $reason += " Stage preserved: $($_.Exception.GetBaseException().Message)" }
                if ($oldMoved) { Finish 'RolledBack' $reason }
                else { Finish 'Canceled' $reason }
            } catch {
                try { SaveState 'RecoveryRequired' "$reason / $($_.Exception.GetBaseException().Message)" } catch { }
            }
        } finally {
            foreach ($handle in @($pipe, $new, $old, $lock)) { if ($null -ne $handle) { $handle.Dispose() } }
        }
        """;
}
