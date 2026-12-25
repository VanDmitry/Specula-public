# Run in a new pwsh process against disposable Debug publishes, never the installed application.
param([Parameter(Mandatory)][string]$Stand)
$ErrorActionPreference = 'Stop'
$Stand = (Resolve-Path -LiteralPath $Stand).Path
$state = Join-Path $Stand State
if (Test-Path $state) { throw 'Use an empty stand' }
foreach ($folder in 'CLI','Desktop') {
    $core = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$Stand/$folder/Specula.Core.dll"))
    if (!$core.Contains('NoNetworkSample')) { throw 'Missing isolated probe' }
}
$env:SPECULA_HOME = $env:SPECULA_D01_HOME = $state
function Invoke-LifetimeReview([string]$action) {
    $window = Start-Process -WindowStyle Hidden -FilePath "$Stand/Desktop/Specula.Pilot.Tests.exe" -ArgumentList '--lifetime',$action -PassThru
    if (!$window.WaitForExit(35000) -or $window.ExitCode -ne 0) { throw "Window $action failed ($($window.ExitCode))" }
}
function Get-SampleRows {
    Get-Content "$state/journal/specula-*.jsonl" | ForEach-Object { ConvertFrom-Json $_ } | Where-Object source -EQ windows
}
try {
    Invoke-LifetimeReview first
    $before = @(Get-SampleRows)
    if (!$before.Count) { throw 'Empty journal' }
    $deadline = [DateTime]::UtcNow.AddSeconds(24)
    do {
        Start-Sleep -Milliseconds 250
        $after = @(Get-SampleRows)
    } until ($after.Count -gt $before.Count -or [DateTime]::UtcNow -gt $deadline)
    if ($after.Count -le $before.Count) { throw 'No headless publication' }
    Invoke-LifetimeReview again
    $rows = @(Get-SampleRows)
    foreach ($row in $rows) {
        if ($row.code -ne 'synthetic_sample' -or !$row.metrics.pid -or !$row.evidence.nodeId -or
            !$row.evidence.collectionSessionId -or $row.metrics.pid -ne $rows[0].metrics.pid -or
            $row.evidence.nodeId -ne $rows[0].evidence.nodeId -or
            $row.evidence.collectionSessionId -ne $rows[0].evidence.collectionSessionId) { throw 'Continuity failure' }
    }
    if (($rows.id | Sort-Object -Unique).Count -ne $rows.Count) { throw 'Duplicate observations' }
    "PASS headless $($before.Count) -> $($after.Count), same pid, node and session after GUI restart"
} finally {
    if (Test-Path "$state/state/node.json") {
        $stop = Start-Process -WindowStyle Hidden -FilePath "$Stand/CLI/Specula.Cli.exe" -ArgumentList 'runtime','stop' -PassThru
        if (!$stop.WaitForExit(10000) -or $stop.ExitCode -ne 0) { throw 'Stop failed' }
        foreach ($file in 'operations/watchdog.lock','journal/collector.lock') {
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            while (Test-Path "$state/$file") {
                try { [IO.File]::Open("$state/$file",'Open','Read','None').Dispose(); break }
                catch [IO.IOException] {
                    if ([DateTime]::UtcNow -gt $deadline) { throw }
                    Start-Sleep -Milliseconds 200
                }
            }
        }
        'PASS explicit stop and lease release'
    }
}
