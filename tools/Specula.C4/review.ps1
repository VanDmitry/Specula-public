param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Destination) { throw 'Choose a new directory for the synthetic run.' }
$exe = (Resolve-Path -LiteralPath $Executable).Path
$root = (New-Item -ItemType Directory -Path $Destination).FullName
$demo = Join-Path $root 'demo'
$store = Join-Path $root 'archive'
$trust = Join-Path $demo 'trust.json'
$until = '2026-12-01T03:10:00Z'

function Invoke-SpeculaReview([string]$Name, [string[]]$Arguments) {
    $json = & $exe @Arguments
    if ($LASTEXITCODE) { throw "C4 command failed ($Name)" }
    [IO.File]::WriteAllLines((Join-Path $root "$Name.json"), [string[]]$json, [Text.UTF8Encoding]::new($false))
    return ($json -join [Environment]::NewLine | ConvertFrom-Json)
}

$null = Invoke-SpeculaReview 'created' @('demo', $demo)
foreach ($node in 'NodeA','NodeB','Guest') {
    $receipt = Invoke-SpeculaReview "import-$node" @('import', $store, $trust, (Join-Path $demo $node))
    $original = (Get-FileHash -LiteralPath (Join-Path $demo "$node.jsonl")).Hash
    if ($original -ne $receipt.payloadSha256) { throw "Changed source: $node" }
}
$repeat = Invoke-SpeculaReview 'repeat' @('import', $store, $trust, (Join-Path $demo 'NodeA'))
$index = Invoke-SpeculaReview 'verified' @('verify', $store, $trust)
if ($repeat.added -ne 0 -or $index.count -ne 114 -or $index.receipts.Count -ne 3) { throw 'Unexpected index' }
$cut = @($store, $trust, 'synthetic', 'source', $until)
$timeline = Invoke-SpeculaReview 'replay' (@('replay') + $cut)
$summary = Invoke-SpeculaReview 'summary' (@('summary') + $cut)
$early = Invoke-SpeculaReview 'before-delivery' @('replay', $store, $trust, 'synthetic', 'receiver', $until)
$shared = Invoke-SpeculaReview 'home' (@('compare') + $cut + @('0','1','1000'))
$other = Invoke-SpeculaReview 'external' (@('compare') + $cut + @('0','2','1000'))
$study = Invoke-SpeculaReview 'evaluation' (@('evaluate') + $cut + @((Join-Path $demo 'study.json')))
if ($timeline.series.Count -ne 3 -or $early.series.Count -ne 0 -or $summary[1].gaps.Count -ne 2 -or
    $shared.differentProvider -or !$shared.sharedUnderlay -or $shared.measurements.Count -ne 35 `
    -or $shared.firstFailures.Count -ne 1 -or !$other.differentProvider -or $other.measurements.Count -ne 38 `
    -or $study.historicalHits -ne 1 -or $study.holdoutHits -ne 1) { throw 'Unexpected replay' }
Write-Output 'C4 synthetic review passed: 114 unique records, 35 shared-network pairs, 38 external pairs.'
