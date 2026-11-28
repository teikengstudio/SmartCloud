# Run in Windows PowerShell as the same user who normally opens SmartCloud.
# Checks local prerequisites. -Launch also runs the adjacent SmartCloud.exe once.
param([string]$AppDirectory = $PSScriptRoot, [switch]$Launch)

$os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
"Windows: build $($os.CurrentBuildNumber).$($os.UBR), architecture $arch"
if ([int]$os.CurrentBuildNumber -lt 19041) { 'Below the SmartCloud target minimum (19041).' }

$directory = (Resolve-Path -LiteralPath $AppDirectory -ErrorAction Stop).ProviderPath
$drive = [System.IO.Path]::GetPathRoot($directory)
$location = if ($drive.StartsWith('\\')) { 'Network' } else { [System.IO.DriveInfo]::new($drive).DriveType }
"Program location: $location"
$exe = Join-Path $directory 'SmartCloud.exe'
foreach ($file in 'SmartCloud.exe', 'SmartCloud.dll', 'SmartCloud.deps.json', 'SmartCloud.runtimeconfig.json', 'SmartCloud.pri', 'Assets\SmartCloud.ico', 'Microsoft.WinUI.dll', 'Microsoft.WindowsAppRuntime.Bootstrap.dll', 'Microsoft.WindowsAppRuntime.Bootstrap.Net.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $directory $file) -PathType Leaf)) { "Missing publish file: $file" }
}
if (Test-Path -LiteralPath $exe -PathType Leaf) {
    "SmartCloud file version: $((Get-Item -LiteralPath $exe).VersionInfo.FileVersion)"
}
$dll = Join-Path $directory 'SmartCloud.dll'
if (Test-Path -LiteralPath $dll -PathType Leaf) {
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $stream = [IO.File]::OpenRead($dll)
            try { "SmartCloud DLL SHA-256: $([BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', ''))" }
            finally { $stream.Dispose() }
        } finally { $sha.Dispose() }
    } catch { 'SmartCloud DLL SHA-256: unavailable.' }
}

$programFiles = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
$root = $env:DOTNET_ROOT_X64
if (!$root) { $root = $env:DOTNET_ROOT }
if (!$root) {
    $root = (Get-ItemProperty 'HKLM:\SOFTWARE\dotnet\Setup\InstalledVersions\x64' -ErrorAction SilentlyContinue).InstallLocation
}
if (!$root) { $root = Join-Path $programFiles 'dotnet' }
foreach ($framework in 'Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App') {
    $versions = @(Get-ChildItem -LiteralPath (Join-Path $root "shared\$framework") -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^10\.\d+\.\d+$' } | Select-Object -ExpandProperty Name)
    "${framework} (x64 root, stable .NET 10): $(if ($versions) { $versions -join ', ' } else { 'not found' })"
}

try {
    $packages = @(Get-AppxPackage -Name 'Microsoft.WindowsAppRuntime.2' -ErrorAction Stop)
    if (!$packages) { 'Windows App Runtime 2: not registered for current user.' }
    foreach ($package in $packages) {
        "Windows App Runtime 2 (current user): $($package.Architecture) $($package.Version) $($package.Status)"
    }
    if (!($packages | Where-Object { $_.Architecture -eq 'X64' -and [version]$_.Version -ge [version]'2.7.0.0' -and $_.Status -eq 'Ok' })) {
        'No healthy x64 Windows App Runtime 2 framework package at 2.7.0.0 or later detected for this user.'
    }
} catch { 'Windows App Runtime 2: package query unavailable.' }

$vc = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -ErrorAction SilentlyContinue
"Visual C++ v14 x64 registration: $(if ($vc.Installed -eq 1) { $vc.Version } else { 'not detected' })"

$since = (Get-Date).AddMinutes(-10)
if ($Launch) {
    $since = Get-Date
    try {
        $process = Start-Process -FilePath $exe -WorkingDirectory $directory -PassThru -ErrorAction Stop
        if ($process.WaitForExit(8000)) { 'SmartCloud exit code: 0x{0:X8}' -f $process.ExitCode }
        else { 'SmartCloud process still running after 8 seconds (not stopped by this script).' }
    } catch {
        $errorCode = $_.Exception.GetBaseException()
        if ($errorCode -is [System.ComponentModel.Win32Exception]) { "SmartCloud launch failed (Win32 code): $($errorCode.NativeErrorCode)" }
        else { 'SmartCloud launch failed (HRESULT): 0x{0:X8}' -f $errorCode.HResult }
    }
}

$events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Application Error'; Id = 1000; StartTime = $since } -ErrorAction SilentlyContinue | ForEach-Object {
    $fields = @{}
    foreach ($field in ([xml]$_.ToXml()).Event.EventData.Data) { $fields[$field.Name] = $field.'#text' }
    if ($fields.AppName -eq 'SmartCloud.exe') {
        $module = [IO.Path]::GetFileName($fields.ModuleName)
        "Crash event 1000: module=$module, exception=$($fields.ExceptionCode)"
    }
})
if ($events) { $events | Select-Object -First 3 }
else { 'No matching Application Error 1000 event detected; this does not rule out a startup failure.' }
