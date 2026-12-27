param([string] $ReleaseName = 'Vantage-0.6.20-win-x64')
$ErrorActionPreference = 'Stop'
if ($ReleaseName -match '^Vantage-(\d+\.\d+\.\d+)-win-x64$') { $version = $Matches[1] }
elseif ($ReleaseName -match '^win-x64-v(\d+\.\d+)$') { $version = '0.' + $Matches[1] }
else { throw 'Expected versioned release name.' }
$root = (Get-Location).Path
$project = Join-Path $root 'CodexControlCenter.App/CodexControlCenter.App.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Run from the project root.' }
[xml] $projectXml = Get-Content -Raw -LiteralPath $project
if ($projectXml.Project.PropertyGroup.Version -ne $version) { throw 'Project version does not match release.' }
$source = Join-Path $root "artifacts/$ReleaseName"
$zipPath = Join-Path $root "artifacts/$ReleaseName.zip"
if (!(Test-Path -LiteralPath $source -PathType Container)) { throw 'Publish directory missing. Run publish.ps1 first.' }
foreach ($folder in @((Split-Path -Parent $source),$source)) {
    if ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked publish path rejected.' }
}
foreach ($binary in @('CodexControlCenter.App.exe','CodexControlCenter.App.dll')) {
    if ((Get-Item -LiteralPath (Join-Path $source $binary)).VersionInfo.ProductVersion -ne $version) { throw "Published version mismatch: $binary" }
}
if (Test-Path -LiteralPath $zipPath) { throw 'ZIP already exists. Preserve it and choose a clean output location.' }
$editor = @('index.html','editor.js','editor.css','editor.worker.js','json.worker.js','css.worker.js','html.worker.js','ts.worker.js','terminal.html','terminal.js','terminal.css','assets/codicon-HWILWMUP.ttf')
$skills = @('codex-control-center-vault/SKILL.md','Workspace/control-center-follow/SKILL.md','Workspace/control-center-review/SKILL.md','Workspace/control-center-session-actions/SKILL.md')
$required = @('CodexControlCenter.App.exe','CodexControlCenter.App.dll','CodexControlCenter.App.deps.json',
    'CodexControlCenter.App.runtimeconfig.json','CodexControlCenter.Core.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll',
    'runtimes/win-x64/native/WebView2Loader.dll')
if ($ReleaseName -like 'Vantage-*') { $required += 'THIRD-PARTY-NOTICES.txt' }
$required += @($editor | ForEach-Object { "EditorWeb/$_" })
$required += @($skills | ForEach-Object { "BundledSkills/$_" })
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $source $name) -PathType Leaf)) { throw "Missing $name" }
}
$manifest = Get-Content -LiteralPath (Join-Path $source 'CodexControlCenter.App.deps.json') -Raw | ConvertFrom-Json -AsHashtable -Depth 64
$libraries = $manifest.targets[$manifest.runtimeTarget.name]
if (!$libraries -or !$libraries.Contains("CodexControlCenter.App/$version")) { throw 'Published dependency manifest version mismatch.' }
$managed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$binaries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
[void] $binaries.Add('CodexControlCenter.App.exe')
foreach ($library in $libraries.Values) {
    foreach ($section in @('runtime','native')) {
        if (!$library[$section]) { continue }
        foreach ($asset in $library[$section].Keys) {
            $leaf = [IO.Path]::GetFileName($asset)
            if ($leaf -notmatch '^[\w.-]+\.(dll|exe)$') { continue }
            [void] $binaries.Add($leaf)
            if ($section -eq 'runtime') { [void] $managed.Add($leaf) }
        }
    }
}
function Test-PortableEntry([string] $name) {
    if ($name -match '(^|/)(\.|\.\.|[^/]*[:\\][^/]*)(/|$)' -or $name -match '^/') { return $false }
    if ($name -in $required) { return $true }
    if ($name -match '^(?:cs|de|es|fr|it|ja|ko|pl|pt-BR|ru|tr|zh-Hans|zh-Hant)/([\w.-]+)\.resources\.dll$') {
        return $managed.Contains($Matches[1] + '.dll')
    }
    return $binaries.Contains($name)
}
$files = @{}
$pending = [Collections.Generic.Stack[string]]::new()
$pending.Push($source)
while ($pending.Count) {
    foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point rejected: $($item.Name)" }
        if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
        $name = $item.FullName.Substring($source.Length + 1).Replace('\','/')
        if ($name -match '(?i)\.(pdb|map)$') { continue }
        if ($name -in @('Microsoft.Web.WebView2.Core.xml','Microsoft.Web.WebView2.WinForms.xml','Microsoft.Web.WebView2.Wpf.xml')) { continue }
        if (!(Test-PortableEntry $name)) { throw "Unexpected publish file: $name" }
        if ($name -match '\.(dll|exe)$') {
            $binary = [IO.File]::OpenRead($item.FullName)
            try {
                if ($binary.ReadByte() -ne 0x4d -or $binary.ReadByte() -ne 0x5a) { throw "Invalid Windows binary: $name" }
            } finally { $binary.Dispose() }
        }
        if ($name -match '^CodexControlCenter\.(App|Core)\.(dll|exe)$') {
            $bytes = [IO.File]::ReadAllBytes($item.FullName)
            $text = [Text.Encoding]::ASCII.GetString($bytes).Replace([string][char]0, '')
            if ($text -match '(?i)[a-z]:[\\/]+Users[\\/]' -or $text.Contains($root,[StringComparison]::OrdinalIgnoreCase)) {
                throw "Local build path found in $name. Publish again without debug symbols."
            }
        }
        $files[$name] = $item.FullName
    }
}
$temp = Join-Path ([IO.Path]::GetTempPath()) ('ccc-release-check-' + [guid]::NewGuid().ToString('N'))
$stagedZip = Join-Path (Split-Path -Parent $zipPath) ('.zip-' + [guid]::NewGuid().ToString('N') + '.tmp')
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $file = [IO.File]::Open($stagedZip, [IO.FileMode]::CreateNew)
    $archive = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in ($files.Keys | Sort-Object)) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $files[$name], $name, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $archive.Dispose() }
    $archive = [IO.Compression.ZipFile]::OpenRead($stagedZip)
    try {
        $seen = @{}
        foreach ($entry in $archive.Entries) {
            if (!(Test-PortableEntry $entry.FullName) -or !$files.ContainsKey($entry.FullName) -or $seen.ContainsKey($entry.FullName)) { throw 'Invalid archive entry.' }
            $seen[$entry.FullName] = $true
        }
        if ($seen.Count -ne $files.Count) { throw 'Archive entry count mismatch.' }
    } finally { $archive.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($stagedZip, $temp)
    foreach ($name in $files.Keys) {
        $original = (Get-FileHash -LiteralPath $files[$name] -Algorithm SHA256).Hash
        $extracted = (Get-FileHash -LiteralPath (Join-Path $temp $name) -Algorithm SHA256).Hash
        if ($original -ne $extracted) { throw "Hash mismatch: $name" }
    }
    [IO.File]::Move($stagedZip, $zipPath)
    Write-Output "ZIP: $zipPath"
    Write-Output "SHA256: $((Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash)"
    Write-Output 'Archive scan and clean extraction hash verification passed. Launch not tested.'
} finally {
    if (Test-Path -LiteralPath $stagedZip -PathType Leaf) { Remove-Item -LiteralPath $stagedZip -Force }
    if (Test-Path -LiteralPath $temp) {
        $resolved = (Resolve-Path -LiteralPath $temp).Path
        if ((Split-Path -Parent $resolved) -ne (Resolve-Path ([IO.Path]::GetTempPath())).Path.TrimEnd('\') -or (Split-Path -Leaf $resolved) -notmatch '^ccc-release-check-[0-9a-f]{32}$') { throw 'Unexpected extraction path.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
