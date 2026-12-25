#requires -Version 7.5
# Read closed archives or snapshots. Never print identifiers, targets or raw data.
param([Parameter(Mandatory)][string[]]$Path)
$ErrorActionPreference='Stop'
function Test-UtcStamp($value) {
    $time=[DateTimeOffset]::MinValue
    return ($value -match '(Z|\+00:00)$' -and [DateTimeOffset]::TryParse($value,[ref]$time))
}
foreach ($name in $Path) {
    $file=Get-Item -LiteralPath $name
    $before=(Get-FileHash -LiteralPath $file.FullName).Hash
    $counts=[ordered]@{rows=0;measurements=0;events=0;schema=0;id=0;node=0;session=0;round=0;startUtc=0;
        endUtc=0;duration=0;method=0;configHash=0;configVersion=0;target=0;socketIP=0;routeLabel=0;unknown=0}
    $stream=$file.OpenRead()
    try {
        if ($file.Extension -eq '.gz') {
            $stream=[IO.Compression.GZipStream]::new($stream,[IO.Compression.CompressionMode]::Decompress)
        }
        $reader=[IO.StreamReader]::new($stream,[Text.UTF8Encoding]::new($false,$true))
        while (($line=$reader.ReadLine()) -ne $null) {
            $counts.rows++
            try { $row=ConvertFrom-Json -InputObject $line -AsHashtable -DateKind String -ErrorAction Stop }
            catch { throw "Invalid JSON at record $($counts.rows)" }
            if ($row.kind -eq 'event') { $counts.events++; continue }
            if ($row.kind -ne 'measurement') { $counts.unknown++; continue }
            $counts.measurements++
            $ev=$row.evidence
            if ($row.schema) { $counts.schema++ }
            if ($row.id -as [guid] -and $row.id -ne [guid]::Empty) { $counts.id++ }
            if ($ev.nodeId -as [guid] -and $ev.nodeId -ne [guid]::Empty) { $counts.node++ }
            if ($ev.collectionSessionId -as [guid] -and $ev.collectionSessionId -ne [guid]::Empty) { $counts.session++ }
            if ($row.round -as [guid] -and $row.round -ne [guid]::Empty) { $counts.round++ }
            if (Test-UtcStamp $row.at) { $counts.startUtc++ }
            if (Test-UtcStamp $row.completedAt) { $counts.endUtc++ }
            if ($null -ne $row.durationMs) { $counts.duration++ }
            if ($row.version) { $counts.method++ }
            if ($row.profile.configuration) { $counts.configHash++ }
            if ($null -ne $ev.configVersion) { $counts.configVersion++ }
            if ($ev.target -or $ev.dns_target) { $counts.target++ }
            if ($ev.remote_ip) { $counts.socketIP++ }
            if ($ev.path) { $counts.routeLabel++ }
        }
    }
    finally { $stream.Dispose() }
    if ($before -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { throw 'Input changed during read' }
    [pscustomobject]$counts
}
