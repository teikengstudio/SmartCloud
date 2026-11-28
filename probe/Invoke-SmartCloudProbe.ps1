# Windows PowerShell 5.1, FullLanguage. Remote: -Stage <private NTFS dir> -Prepare,
# then -Stage <same dir> -Run -Capsule <Base64>. Use the same Windows user/profile.
# Local: -Seal -PublicXml <trusted Prepare output>, with redirected stdin only.
# Stdin: one BOM-free UTF-8 JSON object, at most 8192 bytes excluding optional CRLF/LF.
# Probe fields: Endpoint, LoginName, Password, ExpectedComputer, DiskId, ParentId,
# AllowLegacyHttp, AllowPlainFtp, WriteSample. The executable owns field validation.
param(
    [string]$Stage,
    [switch]$Prepare,
    [switch]$Run,
    [switch]$Seal,
    [string]$Capsule,
    [string]$PublicXml
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$maxInput = 8192
$maxPacket = 8513
$tagBytes = 32
$rsaBytes = 256
$ivOffset = 1 + $rsaBytes
$payloadOffset = $ivOffset + 16

function Clear-Bytes([byte[]]$Buffer) {
    if ($null -ne $Buffer) { [Array]::Clear($Buffer, 0, $Buffer.Length) }
}

function Assert-InputLine([byte[]]$Bytes, [int]$Length) {
    if ($Length -lt 1 -or $Length -gt $maxInput -or
        [Array]::IndexOf($Bytes, [byte]10, 0, $Length) -ge 0 -or
        [Array]::IndexOf($Bytes, [byte]13, 0, $Length) -ge 0 -or
        ($Length -ge 3 -and $Bytes[0] -eq 239 -and $Bytes[1] -eq 187 -and $Bytes[2] -eq 191)) {
        throw 'Invalid UTF-8 input line.'
    }
    [void]$utf8.GetCharCount($Bytes, 0, $Length)
}

# v1: version | RSA-2048 OAEP-SHA1(32-byte AES key || 32-byte HMAC key) |
# 16-byte random IV | AES-256-CBC/PKCS7 ciphertext | HMAC-SHA256(all preceding bytes).
function Protect-Capsule([Security.Cryptography.RSACryptoServiceProvider]$Rsa) {
    $inputStream = $rng = $aes = $transform = $mac = $keys = $aesKey = $macKey = $null
    $buffer = [byte[]]::new($maxInput + 3)
    try {
        $inputStream = [Console]::OpenStandardInput()
        $length = 0
        while ($length -lt $buffer.Length) {
            $n = $inputStream.Read($buffer, $length, $buffer.Length - $length)
            if ($n -eq 0) { break }
            $length += $n
        }
        if ($length -eq $buffer.Length) { throw 'Input too long.' }
        if ($length -gt 0 -and $buffer[$length - 1] -eq 10) {
            $length--
            if ($length -gt 0 -and $buffer[$length - 1] -eq 13) { $length-- }
        }
        Assert-InputLine $buffer $length

        $keys = [byte[]]::new(64)
        $aesKey = [byte[]]::new(32)
        $macKey = [byte[]]::new(32)
        $iv = [byte[]]::new(16)
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        $rng.GetBytes($keys)
        $rng.GetBytes($iv)
        [Buffer]::BlockCopy($keys, 0, $aesKey, 0, 32)
        [Buffer]::BlockCopy($keys, 32, $macKey, 0, 32)
        $wrapped = $Rsa.Encrypt($keys, $true)
        $aes = [Security.Cryptography.AesCryptoServiceProvider]::new()
        $transform = $aes.CreateEncryptor($aesKey, $iv)
        $ciphertext = $transform.TransformFinalBlock($buffer, 0, $length)
        $tagOffset = $payloadOffset + $ciphertext.Length
        $packet = [byte[]]::new($tagOffset + $tagBytes)
        $packet[0] = 1
        [Buffer]::BlockCopy($wrapped, 0, $packet, 1, $rsaBytes)
        [Buffer]::BlockCopy($iv, 0, $packet, $ivOffset, $iv.Length)
        [Buffer]::BlockCopy($ciphertext, 0, $packet, $payloadOffset, $ciphertext.Length)
        $mac = [Security.Cryptography.HMACSHA256]::new($macKey)
        [Buffer]::BlockCopy($mac.ComputeHash($packet, 0, $tagOffset), 0, $packet, $tagOffset, $tagBytes)
        return [Convert]::ToBase64String($packet)
    } finally {
        Clear-Bytes $buffer
        Clear-Bytes $keys
        Clear-Bytes $aesKey
        Clear-Bytes $macKey
        foreach ($item in @($mac, $transform, $aes, $rng, $inputStream)) {
            if ($null -ne $item) { $item.Dispose() }
        }
    }
}

function Unprotect-Capsule([Security.Cryptography.RSACryptoServiceProvider]$Rsa, [string]$Encoded) {
    $keys = $aesKey = $macKey = $plain = $mac = $aes = $transform = $null
    $valid = $false
    try {
        if ($Encoded.Length -gt 11352 -or $Encoded -cnotmatch '\A[A-Za-z0-9+/]+={0,2}\z') {
            throw 'Invalid capsule encoding.'
        }
        $packet = [Convert]::FromBase64String($Encoded)
        $tagOffset = $packet.Length - $tagBytes
        $cipherLength = $tagOffset - $payloadOffset
        if ($packet.Length -gt $maxPacket -or $cipherLength -lt 16 -or
            $cipherLength % 16 -ne 0 -or $packet[0] -ne 1 -or
            [Convert]::ToBase64String($packet) -cne $Encoded) {
            throw 'Invalid capsule framing.'
        }
        $wrapped = [byte[]]::new($rsaBytes)
        [Buffer]::BlockCopy($packet, 1, $wrapped, 0, $rsaBytes)
        $keys = $Rsa.Decrypt($wrapped, $true)
        if ($keys.Length -ne 64) { throw 'Invalid capsule key.' }
        $macKey = [byte[]]::new(32)
        [Buffer]::BlockCopy($keys, 32, $macKey, 0, 32)
        $mac = [Security.Cryptography.HMACSHA256]::new($macKey)
        $tag = $mac.ComputeHash($packet, 0, $tagOffset)
        $difference = 0
        for ($i = 0; $i -lt $tagBytes; $i++) {
            $difference = $difference -bor ($tag[$i] -bxor $packet[$tagOffset + $i])
        }
        if ($difference -ne 0) { throw 'Invalid capsule tag.' }

        $aesKey = [byte[]]::new(32)
        $iv = [byte[]]::new(16)
        [Buffer]::BlockCopy($keys, 0, $aesKey, 0, 32)
        [Buffer]::BlockCopy($packet, $ivOffset, $iv, 0, $iv.Length)
        $aes = [Security.Cryptography.AesCryptoServiceProvider]::new()
        $transform = $aes.CreateDecryptor($aesKey, $iv)
        $plain = $transform.TransformFinalBlock($packet, $payloadOffset, $cipherLength)
        Assert-InputLine $plain $plain.Length
        $valid = $true
        return ,$plain
    } finally {
        if (-not $valid) { Clear-Bytes $plain }
        Clear-Bytes $keys
        Clear-Bytes $aesKey
        Clear-Bytes $macKey
        foreach ($item in @($transform, $aes, $mac)) {
            if ($null -ne $item) { $item.Dispose() }
        }
    }
}

function Get-StageAttributes([string]$Path) {
    try { return [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException] { return $null }
}

function Assert-StageFile([string]$Path) {
    $attributes = Get-StageAttributes $Path
    if ($null -eq $attributes -or
        ($attributes -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint))) {
        throw 'Expected a regular stage file.'
    }
}

function Read-StageFile([string]$Path, [int]$Limit) {
    Assert-StageFile $Path
    $file = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $length = $file.Length
        if ($length -lt 1 -or $length -gt $Limit) { throw 'Invalid stage file length.' }
        $bytes = [byte[]]::new([int]$length)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $n = $file.Read($bytes, $offset, $bytes.Length - $offset)
            if ($n -eq 0) { throw 'Truncated stage file.' }
            $offset += $n
        }
        return ,$bytes
    } finally {
        $file.Dispose()
    }
}

function New-Recipient([string]$Path, [Security.Cryptography.RSACryptoServiceProvider]$Rsa, [byte[]]$Entropy) {
    $blob = $record = $null
    try {
        $blob = $Rsa.ExportCspBlob($true)
        $record = [byte[]]::new(8 + $blob.Length)
        [Buffer]::BlockCopy([BitConverter]::GetBytes([DateTime]::UtcNow.Ticks), 0, $record, 0, 8)
        [Buffer]::BlockCopy($blob, 0, $record, 8, $blob.Length)
        $protected = [Security.Cryptography.ProtectedData]::Protect($record, $Entropy, 'CurrentUser')
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $acl = [Security.AccessControl.FileSecurity]::new()
            $acl.SetAccessRuleProtection($true, $false)
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity.User, 'FullControl', 'Allow'))
        } finally {
            $identity.Dispose()
        }
        # Apply the private ACL at creation, never truncate a colliding path.
        $file = [IO.FileStream]::new($Path, [IO.FileMode]::CreateNew,
            [Security.AccessControl.FileSystemRights]::Write, [IO.FileShare]::None,
            4096, [IO.FileOptions]::None, $acl)
        try {
            try { $file.Write($protected, 0, $protected.Length) }
            finally { $file.Dispose() }
        } catch {
            [IO.File]::Delete($Path)
            throw
        }
    } finally {
        Clear-Bytes $blob
        Clear-Bytes $record
    }
}

function Use-Recipient([string]$Path, [Security.Cryptography.RSACryptoServiceProvider]$Rsa, [byte[]]$Entropy) {
    $record = $blob = $null
    try {
        $protected = Read-StageFile $Path 16384
        $record = [Security.Cryptography.ProtectedData]::Unprotect($protected, $Entropy, 'CurrentUser')
        if ($record.Length -le 8) { throw 'Invalid recipient record.' }
        $issued = [BitConverter]::ToInt64($record, 0)
        $blob = [byte[]]::new($record.Length - 8)
        [Buffer]::BlockCopy($record, 8, $blob, 0, $blob.Length)
        $Rsa.ImportCspBlob($blob)
        if ($Rsa.PublicOnly -or $Rsa.KeySize -ne 2048) { throw 'Invalid recipient key.' }
        # Only delete a recognized recipient. Consume it even if expired or the capsule fails.
        [IO.File]::Delete($Path)
        $now = [DateTime]::UtcNow
        if ($issued -gt $now.Ticks -or $issued -lt $now.AddMinutes(-15).Ticks) {
            throw 'Expired recipient.'
        }
    } finally {
        Clear-Bytes $record
        Clear-Bytes $blob
    }
}

function Invoke-Probe([string]$Exe, [string]$ReportPath, [string]$Directory, [byte[]]$Line) {
    $stdin = $stdout = $stderr = $wire = $null
    $started = $false
    $process = [Diagnostics.Process]::new()
    try {
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = $Exe
        $info.Arguments = '--report "' + $ReportPath + '"'
        $info.WorkingDirectory = $Directory
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $info.RedirectStandardInput = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $process.StartInfo = $info
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $started = $process.Start()
        if (-not $started) { throw 'No probe process.' }
        $stdout = $process.StandardOutput.BaseStream
        $stderr = $process.StandardError.BaseStream
        [void]$stdout.CopyToAsync([IO.Stream]::Null)
        [void]$stderr.CopyToAsync([IO.Stream]::Null)
        # Bypass the framework's stdin StreamWriter encoding and preamble entirely.
        $stdin = $process.StandardInput.BaseStream
        $wire = [byte[]]::new($Line.Length + 1)
        [Buffer]::BlockCopy($Line, 0, $wire, 0, $Line.Length)
        $wire[$wire.Length - 1] = 10
        $write = $stdin.WriteAsync($wire, 0, $wire.Length)
        if (-not $write.Wait([Math]::Max(0, 140000 - [int]$timer.ElapsedMilliseconds))) {
            throw 'Probe stdin timed out.'
        }
        $stdin.Dispose()
        $stdin = $null
        Clear-Bytes $wire
        Clear-Bytes $Line
        if (-not $process.WaitForExit([Math]::Max(0, 140000 - [int]$timer.ElapsedMilliseconds))) {
            throw 'Probe timed out.'
        }
    } finally {
        if ($started -and -not $process.HasExited) {
            try { $process.Kill() } catch { }
            [void]$process.WaitForExit(3000)
        }
        Clear-Bytes $wire
        Clear-Bytes $Line
        foreach ($stream in @($stdin, $stdout, $stderr)) {
            if ($null -ne $stream) { $stream.Dispose() }
        }
        $process.Dispose()
    }
}

$label = '<not validated>'
$phase = 'invalid command options'
$lock = $rsa = $plain = $null
try {
    try {
        if ($args.Count -ne 0 -or ([int][bool]$Prepare + [int][bool]$Run + [int][bool]$Seal) -ne 1) {
            throw 'Select exactly one mode.'
        }
        if ($Seal) {
            $label = '<local seal>'
            $phase = 'sealing failed; supply trusted public XML and redirected UTF-8 stdin'
            if ($Stage -or $Capsule -or -not $PublicXml -or $PublicXml.Length -gt 4096 -or
                -not [Console]::IsInputRedirected) { throw 'Invalid Seal invocation.' }
            # Prepare emits this exact public-only XML shape; never import private XML.
            if ($PublicXml -cnotmatch '\A<RSAKeyValue><Modulus>[A-Za-z0-9+/]+={0,2}</Modulus><Exponent>[A-Za-z0-9+/]+={0,2}</Exponent></RSAKeyValue>\z') {
                throw 'Expected public RSA XML.'
            }
            $rsa = [Security.Cryptography.RSACryptoServiceProvider]::new(2048)
            $rsa.PersistKeyInCsp = $false
            $rsa.FromXmlString($PublicXml)
            if (-not $rsa.PublicOnly -or $rsa.KeySize -ne 2048) { throw 'Invalid public RSA key.' }
            $output = Protect-Capsule $rsa
        } else {
            if ($PublicXml -or ($Prepare -and $Capsule) -or ($Run -and -not $Capsule)) {
                throw 'Invalid remote invocation.'
            }
            $phase = 'stage must be an existing private directory on a local fixed NTFS drive'
            if ($Stage -notmatch '\A[A-Za-z]:\\' -or $Stage.Substring(2) -match '[:/"*?<>|\x00-\x1f]' -or
                $Stage -match '[. ](?:\\|\z)') { throw 'Invalid stage path.' }
            $directory = [IO.Path]::GetFullPath($Stage).TrimEnd([char]'\')
            $root = [IO.Path]::GetPathRoot($Stage)
            if ($directory.Length -le 2) { throw 'Stage cannot be a drive root.' }
            $drive = [IO.DriveInfo]::new($root)
            if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') {
                throw 'Invalid stage drive.'
            }
            for ($parent = [IO.DirectoryInfo]::new($directory); $null -ne $parent; $parent = $parent.Parent) {
                $attributes = [IO.File]::GetAttributes($parent.FullName)
                if (-not ($attributes -band [IO.FileAttributes]::Directory) -or
                    ($attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid stage component.' }
            }
            $label = $directory -replace '[\p{Cc}\p{Cf}]', '?'
            $phase = 'stage lock unavailable; use a fresh stage if a stale lock remains'
            $lock = [IO.FileStream]::new([IO.Path]::Combine($directory, 'SmartCloud.Probe.lock'),
                [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None,
                4096, [IO.FileOptions]::DeleteOnClose)
            $exe = [IO.Path]::Combine($directory, 'SmartCloud.Probe.exe')
            $report = [IO.Path]::Combine($directory, 'SmartCloud.Probe.report.json')
            $recipient = [IO.Path]::Combine($directory, 'SmartCloud.Probe.recipient.dpapi')
            $phase = 'stage contains an existing report or does not contain a regular probe executable'
            Assert-StageFile $exe
            if ($null -ne (Get-StageAttributes $report)) { throw 'Report path already occupied.' }
            $phase = 'Windows cryptography unavailable'
            Add-Type -AssemblyName System.Security
            $rsa = [Security.Cryptography.RSACryptoServiceProvider]::new(2048)
            $rsa.PersistKeyInCsp = $false
            $entropy = $utf8.GetBytes('SmartCloud.Probe.recipient.v1|' + $directory.ToUpperInvariant())
            if ($Prepare) {
                $phase = 'recipient creation failed; an existing recipient is never overwritten'
                $output = $rsa.ToXmlString($false)
                New-Recipient $recipient $rsa $entropy
            } else {
                $phase = 'recipient missing, invalid, expired, or could not be consumed; prepare a fresh stage'
                Use-Recipient $recipient $rsa $entropy
                $phase = 'capsule rejected; recipient was consumed'
                $plain = Unprotect-Capsule $rsa $Capsule
                $phase = 'probe did not complete; any report was left in the stage'
                Invoke-Probe $exe $report $directory $plain
                $phase = 'probe report missing or unreadable; any existing report was left in the stage'
                $reportBytes = Read-StageFile $report 1048576
                $output = $utf8.GetString($reportBytes).TrimStart([char]0xfeff)
                if ([string]::IsNullOrWhiteSpace($output)) { throw 'Empty probe report.' }
                $phase = 'report was read but could not be removed; retrieve it from the stage'
                [IO.File]::Delete($report)
            }
        }
    } finally {
        try {
            Clear-Bytes $plain
            if ($null -ne $rsa) { $rsa.Dispose() }
        } finally {
            if ($null -ne $lock) { $lock.Dispose() }
        }
    }
} catch {
    [Console]::Error.WriteLine('SmartCloud probe [stage: {0}]: {1}.' -f $label, $phase)
    exit 1
}
Write-Output $output
