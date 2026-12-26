$ErrorActionPreference = 'Stop'
try {
    # Read a bounded event and retain only the three registration fields.
    [Console]::InputEncoding = New-Object Text.UTF8Encoding $false
    $buffer = New-Object char[] 65537
    $count = 0
    while ($count -lt $buffer.Length) {
        $read = [Console]::In.Read($buffer, $count, $buffer.Length - $count)
        if ($read -eq 0) { break }
        $count += $read
    }
    if ($count -eq 0 -or $count -gt 65536) { exit 0 }
    $eventData = (-join $buffer[0..($count - 1)]) | ConvertFrom-Json
    if ($eventData.hook_event_name -ne 'SessionStart') { exit 0 }
    $id = [guid]::Empty
    if (![guid]::TryParse([string]$eventData.session_id, [ref]$id)) { exit 0 }
    $cwd = [string]$eventData.cwd
    if ([string]::IsNullOrWhiteSpace($cwd) -or $cwd.Length -gt 4096 -or ![IO.Path]::IsPathRooted($cwd)) { exit 0 }
    $dir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexControlCenter/registrations'
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    $record = @{ threadId = $id.ToString(); cwd = $cwd; observedAtUtc = [DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json -Compress
    $target = Join-Path $dir ($id.ToString() + '.json')
    $temp = Join-Path $dir ([guid]::NewGuid().ToString() + '.tmp')
    try {
        [IO.File]::WriteAllText($temp, $record, (New-Object Text.UTF8Encoding $false))
        if ([IO.File]::Exists($target)) {
            [IO.File]::Replace($temp, $target, [NullString]::Value)
        } else {
            [IO.File]::Move($temp, $target)
        }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
    Get-ChildItem -LiteralPath $dir -Filter '*.json' -File |
        Where-Object { $_.BaseName -match '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$' } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 256 |
        Remove-Item -Force -ErrorAction SilentlyContinue
} catch {
    # Registration is optional and must never interrupt Codex.
}
exit 0


