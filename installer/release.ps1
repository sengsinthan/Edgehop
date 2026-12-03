<#
.SYNOPSIS
    Builds every file of a release into dist\: the setup, the zip, SHA256SUMS.txt and its signature.

.DESCRIPTION
    Runs build.ps1 (publish + setup), zips the publish folder without *.pdb into
    Edgehop-<version>-win-x64.zip, writes SHA256SUMS.txt for both (lowercase hash, two spaces, file
    name, LF) and signs it with the update signing key (update-signing.cs), which checks the signature
    against Edgehop\Update\UpdateKey.cs. Installed copies only install updates signed this way.
    Publishing stays manual; the command is printed at the end (as a pre-release: test it first).

    The key password comes from EDGEHOP_UPDATE_KEY_PASSWORD if set, otherwise it is asked for.

.PARAMETER Version
    Version for the release, e.g. 1.2.0. Defaults to <Version> in Edgehop.csproj.

.PARAMETER KeyPath
    The encrypted signing key. Defaults to %USERPROFILE%\.edgehop\update-signing.key.

.EXAMPLE
    .\installer\release.ps1
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$KeyPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'Edgehop\Edgehop.csproj'
$publish = Join-Path $root 'publish'
$dist = Join-Path $root 'dist'

if (-not $Version) {
    $Version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

& (Join-Path $PSScriptRoot 'build.ps1') -Version $Version

$setupName = "Edgehop-Setup-$Version.exe"
$zipName = "Edgehop-$Version-win-x64.zip"
$zip = Join-Path $dist $zipName
$sums = Join-Path $dist 'SHA256SUMS.txt'

Write-Host "Zipping $zipName..." -ForegroundColor Cyan
if (Test-Path $zip) { Remove-Item $zip -Confirm:$false }
Get-ChildItem $publish -Exclude *.pdb | Compress-Archive -DestinationPath $zip

Write-Host 'Writing SHA256SUMS.txt...' -ForegroundColor Cyan
$lines = foreach ($name in $zipName, $setupName) {
    '{0}  {1}' -f (Get-FileHash (Join-Path $dist $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
}
[IO.File]::WriteAllText($sums, ($lines -join "`n") + "`n")

Write-Host 'Signing SHA256SUMS.txt...' -ForegroundColor Cyan
$signArgs = @('run', '--file', (Join-Path $PSScriptRoot 'update-signing.cs'), '--', 'sign', $sums)
if ($KeyPath) { $signArgs += @('--key', $KeyPath) }
Push-Location $root
try {
    & dotnet @signArgs
    if ($LASTEXITCODE -ne 0) { throw "Signing failed (exit code $LASTEXITCODE)." }
}
finally {
    Pop-Location
}

$files = $setupName, $zipName, 'SHA256SUMS.txt', 'SHA256SUMS.txt.sig' | ForEach-Object { "dist\$_" }
Write-Host "Done. Release files:" -ForegroundColor Green
$files | ForEach-Object { Write-Host "  $_" }
Write-Host ''
Write-Host 'Publish as a pre-release, test it (dev-plan.md, release checklist), then mark it as the latest release:'
Write-Host "  git tag -a v$Version -m `"Edgehop $Version`"; git push origin v$Version"
Write-Host "  gh release create v$Version --prerelease --title `"Edgehop $Version`" --notes-file <notes.md> $($files -join ' ')"
