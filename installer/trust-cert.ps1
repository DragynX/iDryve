<#
.SYNOPSIS
  Trusts DiD's code-signing certificate on this PC, so Windows names "Dragyn Development (dragyn.org)" as the
  verified publisher of DiD's Setup. Run once per PC, as administrator. -Remove undoes it.
.DESCRIPTION
  Adds Dragyn-Development.cer (next to this script) to Trusted Root Certification Authorities for the whole PC.
  From then on, anything signed with that certificate's private key is trusted on this PC, so do this only on
  PCs you own. The key itself stays in the Windows account that made it (installer\make-cert.ps1).
.EXAMPLE
  Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File "<repository folder>\installer\trust-cert.ps1"'
#>
param([switch]$Remove)
$ErrorActionPreference = 'Stop'
$cer = Join-Path $PSScriptRoot 'Dragyn-Development.cer'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'Run this as administrator: it changes the trusted certificates of the whole PC.' }

$thumbprint = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cer).Thumbprint
if ($Remove) {
    Get-ChildItem Cert:\LocalMachine\Root | Where-Object Thumbprint -eq $thumbprint | Remove-Item
    Write-Host "No longer trusted on this PC: $thumbprint"
} else {
    $imported = Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root
    Write-Host "Trusted on this PC: $($imported.Subject) ($($imported.Thumbprint))"
}
Start-Sleep -Seconds 5   # long enough to read when started in its own window
