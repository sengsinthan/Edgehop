<#
.SYNOPSIS
    Builds dist\Edgehop-Setup-<version>.exe.

.DESCRIPTION
    Publishes Edgehop as a self-contained win-x64 release (the target PC needs no .NET) into
    publish\, then compiles installer\Edgehop.iss with Inno Setup 6.
    Install Inno Setup first: winget install JRSoftware.InnoSetup --scope user

.PARAMETER Version
    Version for the app and the installer, e.g. 1.2.0. Defaults to <Version> in Edgehop.csproj.

.EXAMPLE
    .\installer\build.ps1
.EXAMPLE
    .\installer\build.ps1 -Version 1.1.0
#>
[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'Edgehop\Edgehop.csproj'
$publish = Join-Path $root 'publish'
$script = Join-Path $PSScriptRoot 'Edgehop.iss'

if (-not $Version) {
    $Version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must look like 1.2.3 (got '$Version'). Set <Version> in Edgehop.csproj or pass -Version."
}

$candidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($onPath) { $iscc = $onPath.Source }
}
if (-not $iscc) {
    throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup --scope user'
}

Write-Host "Publishing Edgehop $Version..." -ForegroundColor Cyan
if (Test-Path $publish) {
    Remove-Item $publish -Recurse -Force # no stale files from an earlier publish in the installer
}
# Single file without self-extraction: the WPF native DLLs sit next to the exe instead of being
# unpacked to %TEMP% on first start, and so do WPF's two C++/CLI assemblies, which can't load from
# inside the bundle (see Edgehop.csproj). Inno compresses everything, so no compression in the exe.
dotnet publish $project -c Release -r win-x64 --self-contained -p:PublishSingleFile=true "-p:Version=$Version" -o $publish -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE)." }

Write-Host "Compiling the installer with $iscc..." -ForegroundColor Cyan
& $iscc /Q "/DAppVersion=$Version" $script
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit code $LASTEXITCODE)." }

$setup = Join-Path $root "dist\Edgehop-Setup-$Version.exe"
Write-Host "Done: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)" -ForegroundColor Green
