param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path $PSScriptRoot).Path
$target = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $target) { throw 'Choose an unused staging directory.' }
$manifest = @(
    '.gitignore','Directory.Build.props','CodexControlCenter.slnx','README.md','ROADMAP.md','DESIGN.md','THIRD-PARTY-NOTICES.txt',
    'install.ps1','publish.ps1','uninstall.ps1','Signed-Update.ps1','SIGNED-UPDATES.md','Stage-VantageSource.ps1',
    'CodexControlCenter.App/Assets/Workbench.ico','CodexControlCenter.App/Assets/Vantage-dark-256.png',
    'Integration/README.md','Integration/hooks.example.json','Integration/register-session.ps1','Verification/SignedUpdateSmoke.ps1',
    'EditorAssets/package.json','EditorAssets/package-lock.json','EditorAssets/build.mjs',
    'EditorAssets/src/editor.js','EditorAssets/src/index.html','EditorAssets/src/terminal.js','EditorAssets/src/terminal.html',
    '.agents/skills/control-center-release/SKILL.md','.agents/skills/control-center-release/scripts/New-PortableZip.ps1'
)
foreach ($dir in 'CodexControlCenter.App','CodexControlCenter.Core','CodexControlCenter.Tests','Verification/ImageSmoke','Verification/WorkspaceSmoke','Verification/PreviewSmoke') {
    $manifest += "$dir/packages.lock.json"
    foreach ($item in Get-ChildItem -File -LiteralPath (Join-Path $root $dir)) {
        if ($item.Extension -in '.cs','.xaml','.csproj' -and $item.Name -notmatch '_wpftmp|\.user\.|\.g\.cs$') {
            $manifest += "$dir/$($item.Name)"
        }
    }
}
foreach ($skill in 'codex-control-center-vault','control-center','control-center-follow','control-center-review','control-center-session-actions') {
    $manifest += "Integration/skills/$skill/SKILL.md"
}
foreach ($asset in 'index.html','editor.js','editor.css','editor.worker.js','json.worker.js','css.worker.js','html.worker.js','ts.worker.js','terminal.html','terminal.js','terminal.css','assets/codicon-HWILWMUP.ttf') {
    $manifest += "CodexControlCenter.App/EditorWeb/$asset"
}
$pattern = '(?i)([a-z]:[\\/]+Users[\\/]+[^\\/]+[\\/]|-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9_]{24,}|github_pat_[A-Za-z0-9_]{35,}|sk-(?:proj-)?[A-Za-z0-9_-]{28,}|AKIA[A-Z0-9]{16}|xox[baprs]-[A-Za-z0-9-]{24,}|Bearer\s+[A-Za-z0-9._-]{28,}|(?:password|secret|api[_-]?key|access[_-]?token)\s*[:=]\s*["''][a-z0-9_+-]{22,}["''])'
foreach ($relative in $manifest) {
    $file = Join-Path $root $relative
    $item = Get-Item -Force -LiteralPath $file
    while ($item.FullName -ne $root) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked path rejected in $relative" }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory } else { $item = $item.Parent }
    }
    if ($relative -notmatch '\.(ico|png|ttf)$' -and [IO.File]::ReadAllText($file) -match $pattern) { throw "Inspect possible private path or credential in $relative" }
}
foreach ($relative in $manifest) {
    $file = Join-Path $target $relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::Copy((Join-Path $root $relative), $file, $false)
}
Write-Output ("Staged {0} files. Review licenses and secrets manually before publication." -f $manifest.Count)

