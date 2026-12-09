param(
    [Parameter(Mandatory = $true)][string]$CertificatePath,
    [Parameter(Mandatory = $true)][string]$ExportPath,
    [string]$ExecutablePath,
    [string]$ExpectedVersion,
    [string]$ExpectedFilename,
    [string]$Thumbprint = $env:RC_SIGNING_THUMBPRINT
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# A PowerShell 7 parent can pass its module search path to Windows PowerShell.
# Load the signing cmdlets/provider from this process's own module directory.
Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1')

# Reuse the exact certificate already distributed to users, including the old host's.
if (-not $Thumbprint -and (Test-Path -LiteralPath $CertificatePath)) {
    $publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($CertificatePath)
    $Thumbprint = $publicCertificate.Thumbprint
}
$certificates = @(Get-ChildItem -LiteralPath Cert:\CurrentUser\My | Where-Object {
    $usages = @($_.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' } |
        ForEach-Object { $_.EnhancedKeyUsages } | ForEach-Object { $_.Value })
    $_.HasPrivateKey -and $usages -contains '1.3.6.1.5.5.7.3.3'
})
if ($Thumbprint) {
    $signingCertificate = $certificates | Where-Object { $_.Thumbprint -eq $Thumbprint } | Select-Object -First 1
    if (-not $signingCertificate) {
        throw "Signing certificate $Thumbprint with its private key was not found in Cert:\CurrentUser\My. Restore the original key or set RC_SIGNING_THUMBPRINT to a replacement code-signing certificate."
    }
} else {
    $signingCertificate = $certificates | Where-Object {
        $_.Subject -eq 'CN=Remote Control Server' -and $_.NotAfter -gt (Get-Date) -and $_.NotBefore -le (Get-Date)
    } | Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $signingCertificate) {
        Import-Module (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\Modules\PKI\PKI.psd1')
        $signingCertificate = New-SelfSignedCertificate -Type CodeSigningCert `
            -Subject 'CN=Remote Control Server' -FriendlyName 'Remote Control release signing' `
            -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 `
            -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(3)
    }
}
if (-not $signingCertificate.HasPrivateKey -or $signingCertificate.NotBefore -gt (Get-Date) -or $signingCertificate.NotAfter -le (Get-Date)) {
    throw 'The signing certificate must be currently valid and have a private key.'
}

if ($ExecutablePath) {
    if ($ExpectedVersion -or $ExpectedFilename) {
        $versionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExecutablePath)
        if ($versionInfo.OriginalFilename -ne $ExpectedFilename -or
            $versionInfo.FileVersion -ne $ExpectedVersion -or $versionInfo.ProductVersion -ne $ExpectedVersion) {
            throw "Incorrect EXE metadata: OriginalFilename=$($versionInfo.OriginalFilename), FileVersion=$($versionInfo.FileVersion), ProductVersion=$($versionInfo.ProductVersion)"
        }
    }
    $signature = Set-AuthenticodeSignature -LiteralPath $ExecutablePath -Certificate $signingCertificate `
        -HashAlgorithm SHA256 -IncludeChain All
    # An untrusted self-signed root is expected on a new build PC. Do not silently
    # install it as a trusted root or accept missing/invalid/hash-mismatched signatures.
    if (-not $signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $signingCertificate.Thumbprint -or
        $signature.Status.ToString() -notin @('Valid', 'NotTrusted')) {
        throw "Authenticode signing failed: $($signature.Status) $($signature.StatusMessage)"
    }
    Write-Host "Signed: $ExpectedFilename (SHA256; status $($signature.Status))"
}
# Export only the public certificate. The private key never enters the release.
[System.IO.File]::WriteAllBytes($ExportPath, $signingCertificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
Write-Host "Certificate: $($signingCertificate.Subject) [$($signingCertificate.Thumbprint)]"
