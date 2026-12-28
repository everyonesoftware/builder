$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$version = $env:RELEASE_VERSION
if ($version -cnotmatch '\A0\.1\.[1-9][0-9]{0,4}\z' -or -not $env:RELEASE_ARTIFACT_DIR) {
    throw 'The release version and artifact directory are required.'
}
$source = git --no-replace-objects rev-parse HEAD
if ((git --no-replace-objects rev-parse --is-shallow-repository) -ne 'false' -or
    ($env:GITHUB_SHA -and $source -cne $env:GITHUB_SHA) -or
    $version -cne "0.1.$(git --no-replace-objects rev-list --count $source)") {
    throw 'Release version must match the full commit count of the exact source checkout.'
}
if (git status --porcelain --untracked-files=all) { throw 'Build the release from a clean source checkout.' }

$staging = [IO.Path]::GetFullPath($env:RELEASE_ARTIFACT_DIR)
if (Test-Path -LiteralPath $staging) { throw "Stage must not already exist: $staging" }
New-Item -ItemType Directory -Path $staging | Out-Null
$payload = Join-Path $staging 'publish'
dotnet run --project tests/Builder.Core.Tests -c Release
dotnet publish apps/windows/Builder.Windows -c Release -r win-x64 --self-contained false `
    "-p:Version=$version" "-p:SourceRevisionId=$source" -p:DebugType=None -p:DebugSymbols=false -o $payload
if (-not (Test-Path -LiteralPath (Join-Path $payload 'Builder.Extensions.Rust.dll') -PathType Leaf)) {
    throw 'The published application is missing the Rust extension.'
}
dotnet run --project tests/Builder.Windows.Tests -c Release -r win-x64 --no-self-contained `
    -p:BuildProjectReferences=false -- --render-only

$exe = Get-Item -LiteralPath (Join-Path $payload 'Builder.exe')
$assembly = Get-Item -LiteralPath (Join-Path $payload 'Builder.dll')
if ($exe.VersionInfo.FileVersion -cne "$version.0" -or $assembly.VersionInfo.ProductVersion -cne "$version+$source") {
    throw 'Published application version or source SHA does not match the release plan.'
}
$icon = Get-FileHash -LiteralPath 'apps/windows/Builder.Windows/Assets/Builder.ico'
if (-not (Test-Path -LiteralPath (Join-Path $payload "Assets/Shell/$($icon.Hash).dll") -PathType Leaf)) {
    throw 'WindowsCommon shell icon output is missing from the publish directory.'
}

$download = "Builder-$version-win-x64.zip"
if (-not (Test-Path -LiteralPath (Join-Path $payload 'ThirdPartyLicenses/VirtualTerminal.txt') -PathType Leaf)) {
    throw 'The published terminal dependency license is missing.'
}
$zip = Join-Path $staging $download
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
$packages = Join-Path $staging 'velopack'
$packId = 'EveryoneSoftware.Builder'
dotnet tool restore
dotnet tool run vpk -- '[win]' pack --packId $packId --packVersion $version --packTitle Builder `
    --packAuthors 'Everyone Software' --mainExe Builder.exe --runtime win-x64 --channel win-x64 `
    --framework net10.0-x64-desktop --instLocation PerUser --shortcuts StartMenu --noPortable --delta None `
    --packDir $payload --outputDir $packages --icon apps/windows/Builder.Windows/Assets/Builder.ico --yes --skip-updates

$installer = "Builder-$version-win-x64-Setup.exe"
$setup = Join-Path $staging $installer
Move-Item -LiteralPath (Join-Path $packages "$packId-win-x64-Setup.exe") -Destination $setup
$evidence = if ($env:RELEASE_EVIDENCE_DIR) { $env:RELEASE_EVIDENCE_DIR } else { "$staging-evidence" }
& "$PSScriptRoot/test-windows-installer.ps1" -Installer $setup -Version $version -SourceSha $source -Evidence $evidence
Remove-Item -LiteralPath $payload, $packages -Recurse -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$setupHash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
$receipt = Get-Content -LiteralPath (Join-Path $evidence 'summary.json') -Raw | ConvertFrom-Json
if (-not ($receipt.installVerified -and $receipt.launchVerified -and $receipt.uninstallVerified) -or
    $receipt.installerSha256 -cne $setupHash -or $receipt.version -cne $version -or $receipt.sourceSha -cne $source) {
    throw 'Setup bytes or identity do not match the successful lifecycle test.'
}
@{ version = $version; sourceSha = $source; download = $download; sha256 = $hash; installer = $installer; installerSha256 = $setupHash } |
    ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $staging 'build.json') -Encoding utf8NoBOM
Write-Output "Staged $download and $installer from $source"