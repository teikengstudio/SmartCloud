#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$PublicKey,
    [Parameter(Mandatory)][byte[]]$PfxBytes,
    [Parameter(Mandatory)][string]$Password,
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
$certificates = [System.Security.Cryptography.X509Certificates.X509Certificate2Collection]::new()
$rsa = $null
$temporaryPackage = "$PackagePath.$([guid]::NewGuid().ToString('N')).tmp"
try {
    $certificates.Import($PfxBytes, $Password, 'EphemeralKeySet')
    $signers = @($certificates | Where-Object HasPrivateKey)
    if ($signers.Count -ne 1) { throw 'Expected exactly one private-key certificate in the signing PFX.' }
    $signer = $signers[0]
    $rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($signer)
    if ($null -eq $rsa -or $signer.Extensions['2.5.29.37'].EnhancedKeyUsages.Value -cnotcontains '1.3.6.1.5.5.7.3.3') {
        throw 'The PFX must contain an RSA code-signing certificate.'
    }
    if (-not [string]::Equals([Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo()), $PublicKey, [StringComparison]::Ordinal)) {
        throw 'The signing certificate does not match the pinned SmartCloud update public key.'
    }

    $executables = @('SmartCloud.exe', 'SmartCloud.CrashWatcher.exe') | ForEach-Object {
        (Get-Item -LiteralPath (Join-Path $PublishDirectory $_)).FullName
    }
    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signTool = Get-ChildItem -Path "$sdkBin\*\x64\signtool.exe" -File -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Directory.Parent.Name -as [version]) } -Descending | Select-Object -First 1
    if ($null -eq $signTool) {
        $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
        $signTool = Get-ChildItem -Path "$packages\microsoft.windows.sdk.buildtools\*\bin\*\x64\signtool.exe" `
            -File -ErrorAction SilentlyContinue | Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    }
    if ($null -eq $signTool) { throw 'The Windows SDK x64 SignTool was not found.' }
    # SignTool uses the PFX file directly; don't install a certificate in the runner's stores.
    $pfxFile = Join-Path ([IO.Path]::GetTempPath()) "SmartCloud-$([guid]::NewGuid().ToString('N')).pfx"
    try {
        [IO.File]::WriteAllBytes($pfxFile, $PfxBytes)
        $timestamp = if (-not $BuildOnly) { @('/tr', 'http://timestamp.digicert.com', '/td', 'SHA256') }
        & $signTool.FullName sign /f $pfxFile /p $Password /sha1 $signer.Thumbprint /fd SHA256 @timestamp @executables
        if ($LASTEXITCODE -ne 0) { throw "SignTool signing or timestamping failed (exit $LASTEXITCODE)." }
    } finally {
        [IO.File]::Delete($pfxFile)
    }
    $hosted = $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted'
    if (-not $BuildOnly -or $hosted) {
        $root = $null
        $publicCertificate = $null
        $added = $false
        try {
            if ([System.Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($signer.SubjectName.RawData, $signer.IssuerName.RawData)) {
                if (-not $hosted) { throw 'Self-signed Authenticode verification requires a disposable GitHub-hosted runner. Use -BuildOnly locally.' }
                # Trust only the public certificate matching the update pin, only on this runner.
                $publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($signer.RawData)
                $root = [System.Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
                $root.Open('ReadWrite')
                if (-not $root.Certificates.Find('FindByThumbprint', $publicCertificate.Thumbprint, $false).Count) {
                    $root.Add($publicCertificate)
                    $added = $true
                }
            }
            foreach ($executable in $executables) {
                if ($BuildOnly) {
                    & $signTool.FullName verify /pa /all $executable
                } else {
                    & $signTool.FullName verify /pa /all /tw $executable
                }
                if ($LASTEXITCODE -ne 0) { throw "Authenticode verification failed for $executable (exit $LASTEXITCODE)." }
            }
        } finally {
            try { if ($added) { $root.Remove($publicCertificate) } }
            finally {
                if ($null -ne $root) { $root.Dispose() }
                if ($null -ne $publicCertificate) { $publicCertificate.Dispose() }
            }
        }
    }

    [IO.Compression.ZipFile]::CreateFromDirectory($PublishDirectory, $temporaryPackage, 'Optimal', $false)
    $zip = [IO.File]::Open($temporaryPackage, 'Open', 'ReadWrite', 'None')
    try {
        if ($zip.Length -lt 22) { throw 'Invalid ZIP: no end-of-central-directory record.' }
        $zip.Position = $zip.Length - 22
        $reader = [IO.BinaryReader]::new($zip, [Text.Encoding]::ASCII, $true)
        try {
            $marker = $reader.ReadUInt32()
            $zip.Position = $zip.Length - 2
            if ($marker -ne 0x06054B50 -or $reader.ReadUInt16() -ne 0) { throw 'Expected a ZIP with an empty comment.' }
        } finally {
            $reader.Dispose()
        }

        # Hash the original ZIP (including the zero comment length) before embedding the signature.
        $zip.Position = 0
        $digest = [System.Security.Cryptography.SHA256]::HashData($zip)
        $signature = $rsa.SignHash($digest, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $comment = [Text.Encoding]::ASCII.GetBytes('SmartCloud-Signature-v1:' + [Convert]::ToBase64String($signature))
        if ($comment.Length -gt [ushort]::MaxValue -or $zip.Length + $comment.Length -gt 512MB) {
            throw 'The signed package exceeds the SCUP size limits.'
        }
        $zip.Position = $zip.Length - 2
        $zip.WriteByte([byte]($comment.Length -band 0xff))
        $zip.WriteByte([byte]($comment.Length -shr 8))
        $zip.Write($comment, 0, $comment.Length)
    } finally {
        $zip.Dispose()
    }
    [IO.File]::Move($temporaryPackage, $PackagePath)
} finally {
    if ($null -ne $rsa) { $rsa.Dispose() }
    foreach ($certificate in $certificates) { $certificate.Dispose() }
    [IO.File]::Delete($temporaryPackage)
}
