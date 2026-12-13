<#
.SYNOPSIS
  Signs one file with DiD's code-signing certificate (installer\make-cert.ps1). Exit code 0 when signed.
.DESCRIPTION
  Used by build.ps1 for DiD.exe and, through Inno Setup's SignTool, for Setup and its uninstaller.
  A timestamp keeps the signature valid after the certificate expires; without a network the file is signed
  without one, with a warning.
  Until a PC trusts the certificate (installer\trust-cert.ps1), Windows reports the signature's status as
  UnknownError ("not trusted"); that is expected and still counts as signed here.
#>
param([Parameter(Mandatory = $true)][string]$File)
$ErrorActionPreference = 'Stop'
$subject = 'CN=Dragyn Development (dragyn.org)'

$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
    Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date) -and $_.HasPrivateKey } |
    Sort-Object NotAfter -Descending | Select-Object -First 1
if (-not $cert) { throw "No code-signing certificate '$subject' in this account. Run installer\make-cert.ps1 first." }

try {
    $result = Set-AuthenticodeSignature -FilePath $File -Certificate $cert -HashAlgorithm SHA256 `
        -TimestampServer 'http://timestamp.digicert.com'
} catch {
    Write-Warning "Timestamping failed ($($_.Exception.Message)); signing $File without a timestamp"
    $result = $null
}
if (-not $result -or -not $result.SignerCertificate) {
    $result = Set-AuthenticodeSignature -FilePath $File -Certificate $cert -HashAlgorithm SHA256
}
$check = Get-AuthenticodeSignature -FilePath $File
if ($check.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
    throw "Signing $File failed: $($check.Status) $($check.StatusMessage)"
}
Write-Host "Signed $File ($($check.Status))"
exit 0
