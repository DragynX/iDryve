<#
.SYNOPSIS
  Builds dist\iDryve-Setup-<version>.exe.
.DESCRIPTION
  1. Publishes DiD self-contained for win-x64 into bin\publish (a folder of files, not single-file), so the
     target PC needs no .NET runtime, and signs DiD.exe (sign.ps1; the certificate comes from make-cert.ps1,
     run once in this Windows account). Setup and its uninstaller are signed the same way.
  2. Checks that the WinFsp MSI in installer\deps is validly signed by Navimatics, WinFsp's publisher.
  3. Compiles installer\DiD.iss with Inno Setup 6.
  4. Copies the installer to the -CopyTo folder, if one is given and it exists.
  The WinFsp MSI comes from https://github.com/winfsp/winfsp/releases (put it in installer\deps).
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File installer\build.ps1
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File installer\build.ps1 -CopyTo 'D:\shared\apps'
#>
param([string]$Iscc = '', [string]$CopyTo = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'DiD.csproj'
$publish = Join-Path $root 'bin\publish'

$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> in $project" }

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
# A folder, not single-file: in a single-file bundle Assembly.Location is empty, and WinFsp's .NET layer
# reads its own file version from that path, so it fails to load ("The path is empty").
dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

# Signed with the "Dragyn Development (dragyn.org)" certificate from make-cert.ps1, as are Setup and its
# uninstaller (through Inno Setup's SignTool "did" below).
$sign = Join-Path $PSScriptRoot 'sign.ps1'
& powershell -NoProfile -ExecutionPolicy Bypass -File $sign (Join-Path $publish 'DiD.exe')
if ($LASTEXITCODE -ne 0) { throw "Signing DiD.exe failed (exit $LASTEXITCODE). Run installer\make-cert.ps1 once first." }

$msi = Get-ChildItem (Join-Path $PSScriptRoot 'deps') -Filter 'winfsp-*.msi' -ErrorAction SilentlyContinue |
    Sort-Object Name | Select-Object -Last 1
if (-not $msi) { throw 'No winfsp-*.msi in installer\deps. Download it from https://github.com/winfsp/winfsp/releases' }
$signature = Get-AuthenticodeSignature $msi.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'NAVIMATICS LLC') {
    throw "$($msi.Name) is not validly signed by Navimatics: $($signature.Status) $($signature.SignerCertificate.Subject)"
}

if (-not $Iscc) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $Iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $Iscc) { $Iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue).Source }
    if (-not $Iscc) { throw 'Inno Setup 6 not found. Install it: winget install -e --id JRSoftware.InnoSetup --scope user' }
}

# Inno Setup replaces $q with a quote and $f with the quoted file to sign.
$signTool = 'did=powershell.exe -NoProfile -ExecutionPolicy Bypass -File $q' + $sign + '$q $f'
# Setup carries the public certificate and offers to trust it; it finds it in the PC's store by this thumbprint.
$cer = Join-Path $PSScriptRoot 'Dragyn-Development.cer'
$thumbprint = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cer).Thumbprint
& $Iscc "/DAppVersion=$version" "/DWinFspMsi=$($msi.Name)" "/DCertThumbprint=$thumbprint" "/S$signTool" `
    (Join-Path $PSScriptRoot 'DiD.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed (exit $LASTEXITCODE)" }

$setup = Get-Item (Join-Path $root "dist\iDryve-Setup-$version.exe")
$signed = Get-AuthenticodeSignature $setup.FullName
if ($signed.SignerCertificate.Subject -ne 'CN=Dragyn Development (dragyn.org)') {
    throw "$($setup.Name) is not signed by Dragyn Development: $($signed.Status) $($signed.SignerCertificate.Subject)"
}
if ($CopyTo) {
    if (Test-Path -LiteralPath $CopyTo -PathType Container) {
        Copy-Item -LiteralPath $setup.FullName -Destination $CopyTo -Force
        Write-Host "Copied $($setup.Name) to $CopyTo"
    } else {
        Write-Warning "$CopyTo not found; the installer was not copied there"
    }
}
$setup
