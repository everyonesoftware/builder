param(
    [Parameter(Mandatory)][string] $Installer,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $SourceSha,
    [Parameter(Mandatory)][string] $Evidence
)
$ErrorActionPreference = 'Stop'
$packId = 'EveryoneSoftware.Builder'
$tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $Evidence }
$root = [IO.Path]::GetFullPath((Join-Path $tempRoot "builder-installer-$([Guid]::NewGuid().ToString('N'))"))
$registry = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$packId"
$programs = [Environment]::GetFolderPath('Programs')
$shortcut = Join-Path $programs 'Everyone Software/Builder.lnk'
$rootShortcut = Join-Path $programs 'Builder.lnk'
$installedApp = Join-Path $root 'current/Builder.exe'
$updater = Join-Path $root 'Update.exe'
$Evidence = [IO.Path]::GetFullPath($Evidence)

function Invoke-Bounded([string] $Executable, [string[]] $Arguments, [int] $Seconds = 45) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (-not $process.WaitForExit($Seconds * 1000)) {
            $process.Kill($true)
            [void]$process.WaitForExit(5000)
            throw "$Executable timed out."
        }
        if ($process.ExitCode -ne 0) { throw "$Executable returned $($process.ExitCode)." }
    } finally { $process.Dispose() }
}

foreach ($path in $root, $registry, $shortcut, (Join-Path $env:LOCALAPPDATA $packId)) {
    if (Test-Path -LiteralPath $path) { throw "Installer smoke refused an existing Builder install or shortcut: $path" }
}
New-Item -ItemType Directory -Path $Evidence -Force | Out-Null
$receipt = @{ installVerified = $false; launchVerified = $false; uninstallVerified = $false;
    version = $Version; sourceSha = $SourceSha; installerSha256 = (Get-FileHash -LiteralPath $Installer).Hash.ToLowerInvariant() }
$shell = New-Object -ComObject WScript.Shell
$ownRootShortcut = -not (Test-Path -LiteralPath $rootShortcut)
if ($ownRootShortcut) {
    $fixture = $shell.CreateShortcut($rootShortcut)
    $fixture.TargetPath = Join-Path $env:WINDIR 'System32/notepad.exe'
    $fixture.Description = 'Builder installer isolation test'
    $fixture.Save()
}
$rootShortcutHash = (Get-FileHash -LiteralPath $rootShortcut).Hash

function Assert-RootShortcutUnchanged {
    if (-not (Test-Path -LiteralPath $rootShortcut -PathType Leaf) -or
        (Get-FileHash -LiteralPath $rootShortcut).Hash -cne $rootShortcutHash) {
        throw 'Builder Setup changed an unrelated root-level Start menu shortcut.'
    }
}

try {
    Invoke-Bounded $Installer @('--silent', '--installto', $root, '--log', (Join-Path $Evidence 'install.log'))
    Assert-RootShortcutUnchanged
    $registration = Get-ItemProperty -LiteralPath $registry
    if ($registration.DisplayName -cne 'Builder' -or $registration.DisplayVersion -cne $Version -or
        $registration.InstallLocation.TrimEnd('\') -ine $root.TrimEnd('\')) { throw 'Unexpected Builder installer registration.' }
    $link = $shell.CreateShortcut($shortcut)
    $launcher = Join-Path $root 'Builder.exe'
    if ($link.TargetPath -ine $installedApp -and $link.TargetPath -ine $launcher) {
        throw "Builder shortcut points outside the intended launcher: $($link.TargetPath)"
    }
    if (-not (Test-Path -LiteralPath $link.TargetPath -PathType Leaf)) { throw 'The Start menu shortcut target is missing.' }
    $installedAssembly = Get-Item -LiteralPath (Join-Path $root 'current/Builder.dll')
    if ($installedAssembly.VersionInfo.ProductVersion -cne "$Version+$SourceSha") { throw 'Installed Builder assembly identity mismatch.' }
    $receipt.installVerified = $true

    $harness = Join-Path $PSScriptRoot '../tests/Builder.Windows.Tests/bin/Release/net10.0-windows/win-x64/Builder.Windows.Tests.exe'
    Invoke-Bounded ([IO.Path]::GetFullPath($harness)) @($installedApp, '--installed-smoke') 45
    $receipt.launchVerified = $true

    Invoke-Bounded $updater @('--uninstall', '--silent', '--log', (Join-Path $Evidence 'uninstall.log'))
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $remaining = @( @($root, $registry, $shortcut) | Where-Object { Test-Path -LiteralPath $_ } )
        if (-not $remaining.Count) { break }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($remaining.Count) { throw "Builder uninstall left: $($remaining -join ', ')" }
    Assert-RootShortcutUnchanged
    $receipt.uninstallVerified = $true
    Write-Output 'PASS Velopack installation, Start menu, launch and uninstall'
} finally {
    try {
        if (-not $receipt.uninstallVerified -and (Test-Path -LiteralPath $updater -PathType Leaf)) {
            Invoke-Bounded $updater @('--uninstall', '--silent', '--log', (Join-Path $Evidence 'cleanup-uninstall.log'))
        }
    } finally {
        if ($ownRootShortcut -and (Test-Path -LiteralPath $rootShortcut -PathType Leaf) -and
            (Get-FileHash -LiteralPath $rootShortcut).Hash -ceq $rootShortcutHash) {
            Remove-Item -LiteralPath $rootShortcut
        }
        $receipt | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Evidence 'summary.json') -Encoding utf8NoBOM
    }
}