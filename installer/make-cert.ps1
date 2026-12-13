<#
.SYNOPSIS
  Creates DiD's code-signing certificate in this Windows account (once) and exports its public part.
.DESCRIPTION
  Self-signed, named "Dragyn Development (dragyn.org)". Windows shows that name as
  the verified publisher of DiD's Setup only on PCs that trust the certificate (installer\trust-cert.ps1, run as
  administrator); any other PC still shows "Unknown publisher".
  The private key is created non-exportable in Cert:\CurrentUser\My and never leaves this account. Running the
  script again reuses the certificate. The public part goes to installer\Dragyn-Development.cer.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File installer\make-cert.ps1
#>
$ErrorActionPreference = 'Stop'
$subject = 'CN=Dragyn Development (dragyn.org)'
$cer = Join-Path $PSScriptRoot 'Dragyn-Development.cer'

$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
    Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) -and $_.HasPrivateKey } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
if ($cert) {
    Write-Host "Using the existing certificate $($cert.Thumbprint), valid until $($cert.NotAfter)"
} else {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\CurrentUser\My `
        -KeyExportPolicy NonExportable -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(10)
    Write-Host "Created the certificate $($cert.Thumbprint), valid until $($cert.NotAfter)"
}
Export-Certificate -Cert $cert -FilePath $cer -Type CERT | Out-Null
Write-Host "Public certificate: $cer"
