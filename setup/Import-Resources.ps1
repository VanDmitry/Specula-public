#requires -Version 7.5
[CmdletBinding()]
param([string]$Archive, [switch]$DesktopOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$inventory = Join-Path $PSScriptRoot 'Resources.sha256'
$expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
$directories = @('assets/Pilot', 'src/Specula.Desktop/Iris')
if (!$DesktopOnly) { $directories += 'assets/Initium' }
$requiredCount = if ($DesktopOnly) { 189 } else { 229 }
foreach ($line in Get-Content -LiteralPath $inventory) {
    if ($line -cnotmatch '^([A-F0-9]{64})  ((assets/(Pilot|Initium)|src/Specula.Desktop/Iris)/[A-Za-z0-9_./-]+)$' -or
        $line.Contains('..')) { throw 'Invalid resource inventory' }
    if ($DesktopOnly -and $Matches[2].StartsWith('assets/Initium/', [StringComparison]::Ordinal)) { continue }
    $expected.Add($Matches[2], $Matches[1])
}
if ($expected.Count -ne $requiredCount) { throw 'Incomplete resource inventory' }

function Test-Resources([string]$Base) {
    foreach ($directory in $directories) {
        $path = Join-Path $Base $directory
        $items = @(Get-ChildItem -LiteralPath $path -Force -Recurse)
        if ((Get-Item -LiteralPath $path -Force).LinkType -or ($items | Where-Object LinkType)) {
            throw 'Linked resources are not supported'
        }
        foreach ($file in $items | Where-Object { !$_.PSIsContainer }) {
            $name = [IO.Path]::GetRelativePath($Base, $file.FullName).Replace('\','/')
            if (!$expected.ContainsKey($name)) { throw "Unexpected file: $name" }
        }
    }
    foreach ($entry in $expected.GetEnumerator()) {
        $path = Join-Path $Base $entry.Key
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $entry.Value) {
            throw "Unexpected SHA-256: $($entry.Key)"
        }
    }
}

if ($Archive) {
    $missing = @($directories | Where-Object { !(Test-Path -LiteralPath (Join-Path $root $_)) })
    $temp = [IO.Directory]::CreateTempSubdirectory('specula-art-')
    try {
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
        try {
            if ($zip.Entries.Count -ne $expected.Count) { throw 'Unexpected resource count' }
            foreach ($entry in $zip.Entries) {
                if (!$expected.ContainsKey($entry.FullName)) { throw 'Unexpected archive entry' }
                $target = Join-Path $temp.FullName $entry.FullName
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $false)
            }
        } finally { $zip.Dispose() }
        Test-Resources $temp.FullName
        foreach ($entry in $expected.GetEnumerator()) {
            $existing = Join-Path $root $entry.Key
            if ((Test-Path -LiteralPath $existing) -and (Get-FileHash -LiteralPath $existing).Hash -cne $entry.Value) {
                throw "Existing resource differs: $($entry.Key)"
            }
        }
        foreach ($directory in $missing) {
            $destination = Join-Path $root $directory
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
            Copy-Item -LiteralPath (Join-Path $temp.FullName $directory) -Destination $destination -Recurse
        }
    } finally { $temp.Delete($true) }
}
Test-Resources $root
Write-Host "Verified $($expected.Count) resources"
