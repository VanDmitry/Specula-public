#requires -Version 7.5
# INITIUM R3. Select original runtime bytes only, never the review boards.
param([switch]$VerifyOnly,[Parameter(Mandatory)][string]$Out)
$ErrorActionPreference='Stop'
$Out=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
$rows=Get-Content -LiteralPath "$PSScriptRoot/Initium-Art.sha256"
# Pin the ordered list independently of Git line endings.
$bytes=[Text.Encoding]::UTF8.GetBytes($rows -join [char]10)
if([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ne
    '8BDDE6670B51801E1A68E51A3F1699C0759485F058886FDD13A8EAAFDC50A658'){
    throw 'Unexpected INITIUM R3 inventory'
}
function Assert-ArtHash([string]$File, [string]$Digest) {
    if((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ne $Digest){
        throw "Unexpected SHA-256 for $(Split-Path $File -Leaf)"
    }
}
$items=@(Get-ChildItem -LiteralPath $Out -Force -Recurse)
if((Get-Item -LiteralPath $Out -Force).LinkType -or ($items | Where-Object LinkType) -or
    @($items | Where-Object { !$_.PSIsContainer }).Count -ne $rows.Count){
    throw 'Unexpected INITIUM asset tree'
}
foreach($row in $rows){
    Assert-ArtHash (Join-Path $Out $row.Substring(66)) $row.Substring(0,64)
}
Write-Host "INITIUM R3 verified $($rows.Count) assets"
