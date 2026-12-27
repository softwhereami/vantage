param([Parameter(Mandatory)][string]$CoreDll,[Parameter(Mandatory)][string]$FixtureDll,[Parameter(Mandatory)][string]$CurrentExe)
$ErrorActionPreference='Stop'
$root=Join-Path ([IO.Path]::GetTempPath()) ('Vantage-update-fixture-'+[guid]::NewGuid().ToString('N'))
$target=Join-Path $root 'Programs/CodexControlCenter'
$script=Join-Path (Split-Path $PSScriptRoot -Parent) 'Signed-Update.ps1'
$prior=$env:LOCALAPPDATA
try {
    $env:LOCALAPPDATA=$root
    New-Item -ItemType Directory $target -Force | Out-Null
    Copy-Item -LiteralPath $CoreDll -Destination (Join-Path $target 'CodexControlCenter.Core.dll')
    Copy-Item -LiteralPath $CurrentExe -Destination (Join-Path $target 'CodexControlCenter.App.exe')
    $zip=Join-Path $root 'fixture.zip'
    $archive=[IO.Compression.ZipFile]::Open($zip,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach($name in @('CodexControlCenter.App.exe','CodexControlCenter.App.dll','CodexControlCenter.Core.dll',
            'CodexControlCenter.App.deps.json','CodexControlCenter.App.runtimeconfig.json','EditorWeb/index.html','EditorWeb/editor.js')) {
            $entry=$archive.CreateEntry($name)
            $stream=$entry.Open()
            try {
                $bytes=if($name -in @('CodexControlCenter.App.exe','CodexControlCenter.App.dll')) { [IO.File]::ReadAllBytes($FixtureDll) } else { [Text.Encoding]::UTF8.GetBytes('fixture') }
                $stream.Write($bytes,0,$bytes.Length)
            } finally { $stream.Dispose() }
        }
    } finally { $archive.Dispose() }
    $key=[Security.Cryptography.ECDsa]::Create()
    $key.KeySize=256
    try {
        $pub=Join-Path $root 'publisher.spki'
        [IO.File]::WriteAllBytes($pub,$key.ExportSubjectPublicKeyInfo())
        $version=[Version](([Diagnostics.FileVersionInfo]::GetVersionInfo($FixtureDll).ProductVersion).Split('+')[0])
        $json=@{Product='Vantage';Version=$version.ToString(3);Runtime='win-x64';Size=(Get-Item $zip).Length;
            Sha256=(Get-FileHash $zip).Hash;ValidUntil=[DateTimeOffset]::UtcNow.AddHours(1).ToString('O');Notes='Fixture'} | ConvertTo-Json -Compress
        $manifest=Join-Path $root 'release.json'
        $signature=Join-Path $root 'release.sig'
        $bytes=[Text.Encoding]::UTF8.GetBytes($json)
        [IO.File]::WriteAllBytes($manifest,$bytes)
        [IO.File]::WriteAllBytes($signature,$key.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256))
    } finally { $key.Dispose() }
    $fingerprint=(Get-FileHash $pub).Hash
    $args=@('-NoProfile','-NonInteractive','-File',$script,'-Package',$zip,'-Manifest',$manifest,'-Signature',$signature,'-PublisherKey',$pub,'-PublisherKeySha256',$fingerprint)
    & pwsh @args -WhatIf
    if($LASTEXITCODE) { throw 'WhatIf failed.' }
    & pwsh @args '-Confirm:$false'
    if($LASTEXITCODE) { throw 'Signed update failed.' }
    $actual=[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $target 'CodexControlCenter.App.exe')).ProductVersion
    if(-not $actual.StartsWith($version.ToString(3))) { throw 'Installed version mismatch.' }
    if(@(Get-ChildItem (Split-Path $target) -Directory -Filter '.vantage-backup-*').Count -ne 1) { throw 'Backup missing.' }
    Write-Output 'Signed update and WhatIf passed in an isolated installation.'
} finally {
    $env:LOCALAPPDATA=$prior
    if(Test-Path -LiteralPath $root) {
        $resolved=(Resolve-Path -LiteralPath $root).Path
        if((Split-Path -Parent $resolved) -ne [IO.Path]::GetTempPath().TrimEnd('\') -or (Split-Path -Leaf $resolved) -notmatch '^Vantage-update-fixture-[0-9a-f]{32}$') { throw 'Unexpected fixture path.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
