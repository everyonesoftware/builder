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

$staging = [IO.Path]::GetFullPath($env:RELEASE_ARTIFACT_DIR)
if (Test-Path -LiteralPath $staging) { throw "Stage must not already exist: $staging" }
New-Item -ItemType Directory -Path $staging | Out-Null
$payload = Join-Path $staging 'publish'
dotnet run --project tests/Builder.Core.Tests -c Release
dotnet publish apps/windows/Builder.Windows -c Release -r win-x64 --self-contained false `
    "-p:Version=$version" "-p:SourceRevisionId=$source" -p:DebugType=None -p:DebugSymbols=false -o $payload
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
$zip = Join-Path $staging $download
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
Remove-Item -LiteralPath $payload -Recurse -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
@{ version = $version; sourceSha = $source; download = $download; sha256 = $hash } |
    ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $staging 'build.json') -Encoding utf8NoBOM
Write-Output "Staged $download from $source ($hash)"