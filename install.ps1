param(
    [ValidateSet('win-x64','win-x64-v2','win-x64-v3','win-x64-v4','win-x64-v4.1','win-x64-v5','win-x64-v6','win-x64-v6.1','win-x64-v6.2','win-x64-v6.3','win-x64-v6.4','win-x64-v6.5','win-x64-v6.6','win-x64-v6.7','win-x64-v6.8','win-x64-v6.9','win-x64-v6.10','win-x64-v6.11','win-x64-v6.12','win-x64-v6.13','win-x64-v6.14','Vantage-0.6.15-win-x64','Vantage-0.6.16-win-x64','Vantage-0.6.17-win-x64','Vantage-0.6.18-win-x64','Vantage-0.6.19-win-x64','Vantage-0.6.20-win-x64')][string]$ReleaseName = 'Vantage-0.6.20-win-x64',
    [switch]$Update, [switch]$Startup, [switch]$NoStartup, [switch]$DesktopShortcut
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot ("artifacts\" + $ReleaseName)
$programs = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs'))
$target = Join-Path $programs 'CodexControlCenter'
$executablename = 'CodexControlCenter.App.exe'
$exe = Join-Path $target $executablename

function Assert-InstallPath([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    $leaf = [IO.Path]::GetFileName($full)
    if ([IO.Path]::GetDirectoryName($full) -ne $programs -or
        $leaf -notmatch '^(CodexControlCenter|\.CodexControlCenter-(stage|backup)-[0-9a-f]{32})$') {
        throw "Unexpected installation path: $full"
    }
    foreach ($item in @($programs, $full)) {
        if ((Test-Path -LiteralPath $item) -and ((Get-Item -LiteralPath $item -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Reparse point is unsupported: $item"
        }
    }
    return $full
}

function Assert-AppClosed {
    if (Get-Process -Name 'CodexControlCenter.App' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
        throw 'Exit the installed app using its tray menu before updating.'
    }
}

if ((Test-Path -LiteralPath $source) -and ((Get-Item -LiteralPath $source -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Release directory cannot be a reparse point.' }
if (!(Test-Path -LiteralPath (Join-Path $source $executablename) -PathType Leaf)) {
    throw 'Build the portable release with publish.ps1 before installing.'
}
if ($ReleaseName -eq 'win-x64-v6.2' -and !(Test-Path -LiteralPath (Join-Path $source 'BundledSkills/codex-control-center-vault/SKILL.md') -PathType Leaf)) {
    throw 'The portable release is missing its bundled Vault skill.'
}
if ($Update) {
    $null = Assert-InstallPath $target
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'No installed copy found to update.' }
    Assert-AppClosed
    $stage = Join-Path $programs ('.CodexControlCenter-stage-' + [guid]::NewGuid().ToString('N'))
    $backup = Join-Path $programs ('.CodexControlCenter-backup-' + [guid]::NewGuid().ToString('N'))
    $null = Assert-InstallPath $stage
    New-Item -ItemType Directory -Path $stage | Out-Null
    Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $stage -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination $stage
    foreach ($file in @($executablename, 'EditorWeb/index.html', 'EditorWeb/editor.js')) {
        if (!(Test-Path -LiteralPath (Join-Path $stage $file) -PathType Leaf)) { throw "Staged file missing: $file" }
    }
    Assert-AppClosed
    $null = Assert-InstallPath $target
    $null = Assert-InstallPath $stage
    $null = Assert-InstallPath $backup
    [IO.Directory]::Move($target, $backup)
    try {
        $null = Assert-InstallPath $stage
        $null = Assert-InstallPath $target
        [IO.Directory]::Move($stage, $target)
    }
    catch {
        if (!(Test-Path -LiteralPath $target)) {
            $null = Assert-InstallPath $backup
            $null = Assert-InstallPath $target
            [IO.Directory]::Move($backup, $target)
        }
        throw
    }
    Write-Output "Updated $exe. Previous installation retained at $backup"
    return
}

$null = Assert-InstallPath $target
if (Test-Path -LiteralPath $target) {
    throw "Installation folder already exists. Use -Update to replace it: $target"
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $target -Recurse -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination $target
$shell = New-Object -ComObject WScript.Shell
$shortcutFolders = @([Environment]::GetFolderPath('Programs'))
if ($DesktopShortcut) { $shortcutFolders += [Environment]::GetFolderPath('DesktopDirectory') }
foreach ($folder in $shortcutFolders) {
    $link = $shell.CreateShortcut((Join-Path $folder 'Vantage.lnk'))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $target
    $link.Save()
}
if ($Startup -and -not $NoStartup) {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    New-ItemProperty -LiteralPath $key -Name 'CodexControlCenter' -Value ('"' + $exe + '" --start-minimized') -Force | Out-Null
}
Write-Output "Installed Vantage to $exe"

