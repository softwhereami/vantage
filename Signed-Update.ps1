[CmdletBinding(SupportsShouldProcess=$true,ConfirmImpact='High')]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$Signature,
    [Parameter(Mandatory)][string]$PublisherKey,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PublisherKeySha256,
    [switch]$Rollback
)
$ErrorActionPreference = 'Stop'
# PublisherKey must be obtained and verified independently of the release package.
$keyPath = (Resolve-Path -LiteralPath $PublisherKey).Path
$key = [IO.File]::ReadAllBytes($keyPath)
if ($key.Length -gt 1024 -or (Get-FileHash -LiteralPath $keyPath -Algorithm SHA256).Hash -ne $PublisherKeySha256) {
    throw 'The publisher key does not match the independently trusted fingerprint.'
}
$root = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs/CodexControlCenter'))
$dll = Join-Path $root 'CodexControlCenter.Core.dll'
if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'Installed Vantage core is missing.' }
Add-Type -Path $dll
$trust = [CodexControlCenter.Core.ReleaseTrust]::FromPublicKey($key)
$updater = [CodexControlCenter.Core.OfflineReleaseInstaller]::new($trust)
$manifestBytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Manifest).Path)
$signatureBytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Signature).Path)
$release = $updater.Review($manifestBytes,$signatureBytes,[DateTimeOffset]::UtcNow)
$operation = if ($Rollback) { 'Roll back' } else { 'Update' }
Write-Output ("{0} Vantage to {1} ({2}). Notes: {3}" -f $operation,$release.Version,$release.Runtime,$release.Notes)
if ($PSCmdlet.ShouldProcess($root,"$operation to publisher-signed version $($release.Version)")) {
    $result = $updater.Install($root,(Resolve-Path -LiteralPath $Package).Path,$manifestBytes,$signatureBytes,$Rollback.IsPresent,[DateTimeOffset]::UtcNow)
    Write-Output ("Installed {0}. Previous installation retained at {1}. User data was not rolled back." -f $result.Version,$result.BackupPath)
}
