$ErrorActionPreference = 'Stop'
$programs = (Resolve-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs')).Path
$expected = Join-Path $programs 'CodexControlCenter'
$target = (Resolve-Path -LiteralPath $PSScriptRoot).Path
if ($target -ne $expected -or ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Run this script from the installed Vantage folder.'
}
$exe = Join-Path $target 'CodexControlCenter.App.exe'
if (Get-Process -Name 'CodexControlCenter.App' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'Exit the installed app using its tray menu before uninstalling.'
}
$startupKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$startup = Get-ItemPropertyValue -LiteralPath $startupKey -Name 'CodexControlCenter' -ErrorAction SilentlyContinue
if ($startup -eq ('"' + $exe + '" --start-minimized')) {
    Remove-ItemProperty -LiteralPath $startupKey -Name 'CodexControlCenter'
}
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('DesktopDirectory'))) {
    foreach ($name in @('Vantage.lnk','Codex Control Center.lnk')) {
        $link = Join-Path $folder $name
        if ((Test-Path -LiteralPath $link) -and $shell.CreateShortcut($link).TargetPath -eq $exe) {
            Remove-Item -LiteralPath $link
        }
    }
}
Set-Location -LiteralPath $programs
Remove-Item -LiteralPath $target -Recurse -Force
Write-Output 'Uninstalled. Session index and personal data remain under Local AppData.'
