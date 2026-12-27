param([ValidateSet('win-x64','win-x64-v2','win-x64-v3','win-x64-v4','win-x64-v4.1','win-x64-v5','win-x64-v6','win-x64-v6.1','win-x64-v6.2','win-x64-v6.3','win-x64-v6.4','win-x64-v6.5','win-x64-v6.6','win-x64-v6.7','win-x64-v6.8','win-x64-v6.9','win-x64-v6.10','win-x64-v6.11','win-x64-v6.12','win-x64-v6.13','win-x64-v6.14','Vantage-0.6.15-win-x64','Vantage-0.6.16-win-x64','Vantage-0.6.17-win-x64','Vantage-0.6.18-win-x64','Vantage-0.6.19-win-x64','Vantage-0.6.20-win-x64')][string] $ReleaseName = 'Vantage-0.6.20-win-x64')

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$output = Join-Path $root ('artifacts/' + $ReleaseName)
$project = Join-Path $root 'CodexControlCenter.App/CodexControlCenter.App.csproj'
$editor = Join-Path $root 'CodexControlCenter.App/EditorWeb'
foreach ($asset in @('index.html', 'editor.js', 'editor.css', 'editor.worker.js', 'json.worker.js', 'css.worker.js', 'html.worker.js', 'ts.worker.js')) {
    if (!(Test-Path (Join-Path $editor $asset) -PathType Leaf)) { throw "Missing editor asset: $asset" }
}
if (Test-Path $output) { throw "Publish directory already exists. Move or remove it before publishing: $output" }
$stage = Join-Path $root ('artifacts/.publish-' + [guid]::NewGuid().ToString('N'))
try {
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:ContinuousIntegrationBuild=true -p:DebugSymbols=false -p:DebugType=None -p:RestoreLockedMode=true -o $stage
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
    foreach ($file in @('CodexControlCenter.App.exe', 'EditorWeb/index.html', 'EditorWeb/editor.js', 'THIRD-PARTY-NOTICES.txt', 'BundledSkills/codex-control-center-vault/SKILL.md', 'BundledSkills/Workspace/control-center-follow/SKILL.md', 'BundledSkills/Workspace/control-center-review/SKILL.md', 'BundledSkills/Workspace/control-center-session-actions/SKILL.md')) {
        if (!(Test-Path (Join-Path $stage $file) -PathType Leaf)) { throw "Publish output missing: $file" }
    }
    Move-Item -LiteralPath $stage -Destination $output
    Write-Host "Published to $output"
}
finally {
    if (Test-Path -LiteralPath $stage) {
        $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
        $artifacts = (Resolve-Path -LiteralPath (Join-Path $root 'artifacts')).Path
        if ((Split-Path -Parent $resolvedStage) -ne $artifacts -or (Split-Path -Leaf $resolvedStage) -notmatch '^\.publish-[0-9a-f]{32}$') {
            throw "Unexpected staging path: $resolvedStage"
        }
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}


