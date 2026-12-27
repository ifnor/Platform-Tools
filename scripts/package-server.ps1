param(
    [Parameter(Mandatory = $true)][string]$Version,
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root "artifacts\PlatformTools-Server-$Version-$Runtime"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publish | Out-Null

dotnet publish (Join-Path $root 'src\PlatformTools.Server\PlatformTools.Server.csproj') `
    -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
    -p:Version=$Version -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for PlatformTools.Server ($Runtime)" }

Get-ChildItem $publish -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item (Join-Path $root 'THIRD_PARTY_NOTICES.md') $publish -Force
if (Test-Path (Join-Path $root 'deploy\README.md')) {
    Copy-Item (Join-Path $root 'deploy\README.md') (Join-Path $publish 'README.md') -Force
}

$zip = Join-Path $root "artifacts\PlatformTools-Server-$Version-$Runtime-portable.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip -CompressionLevel Optimal
Write-Host $zip
