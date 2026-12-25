#requires -Version 7.5
# Current local observer only. No elevation, trace, policy change or raw event output.
[CmdletBinding()]
param([switch]$VerifyOnly,[ValidateSet('direct','xray')][string]$Channel='direct')
$ErrorActionPreference='Stop'
function Get-ObserverMatch {
    $local=[Environment]::GetFolderPath('LocalApplicationData')
    $root=Join-Path $local 'Specula-Partner'
    $path=Join-Path $root "state\$Channel-denial.json"
    $item=Get-Item -LiteralPath $path
    if($item.Length -gt 1024 -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){return}
    $s=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json -DateKind Offset
    $age=([datetimeoffset]::UtcNow-$s.at).TotalSeconds
    if($age -lt 0 -or $age -gt 600 -or [guid]$s.round -eq [guid]::Empty -or
        $s.sourcePort -lt 1 -or $s.sourcePort -gt 65535 -or $s.processNumber -lt 1 -or $s.adapter -lt 1){return}
    $proc=Get-Process -Id $s.processNumber
    if($proc.Path -ine (Join-Path $local 'Programs\Specula-Partner\CLI\Specula.Cli.exe') -or
        [datetimeoffset]$proc.StartTime -gt $s.at){return}
    $settings=Get-Content -LiteralPath (Join-Path $root 'settings.local.json') -Raw|ConvertFrom-Json
    $cfg=$settings.direct
    $port=[int]$s.destinationPort
    if($Channel -eq 'direct'){
        $source='direct'
        $address=$cfg.connectAddress
        $configured=if($cfg.url){([uri]$cfg.url).Port}else{8443}
        if(!$port){$port=8443}
        if($port -ne $configured){return}
    }else{
        # NodeA uses the same pinned VPS as SSH. Never infer another endpoint.
        if(!$settings.xrayBinding -or !$settings.ssh.host -or $port -lt 1 -or $port -gt 65535){return}
        $source='xray-new'
        $address=$settings.ssh.host
    }
    $tuple="$($cfg.sourceAddress)|$address|$port"
    $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple)))
    if($cfg.interfaceIndex -ne $s.adapter -or $s.digest -cne $digest){return}
    $journal=Get-ChildItem -LiteralPath (Join-Path $root 'journal') -File -Filter 'specula-*.jsonl' |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if(!$journal -or $journal.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){return}
    $rows=@(Get-Content -LiteralPath $journal.FullName -Tail 128 |
        ConvertFrom-Json -DateKind Offset | Where-Object {$_.source -eq $source -and $_.kind -eq 'measurement'})
    if(!$rows.Count -or $rows[-1].round -ne $s.round -or @($rows|Where-Object round -eq $s.round).Count -ne 1){return}
    $r=$rows[-1]
    if($r.state -ne 'unavailable' -or !$r.at -or !$r.completedAt -or
        $s.at -lt $r.at -or $s.at -gt $r.completedAt -or $r.evidence.interface_index -ne $s.adapter -or
        $r.evidence.exception_type -ne 'SocketException'){return}
    if($Channel -eq 'direct'){
        if($r.code -ne 'probe_error' -or $r.evidence.port -ne [string]$port -or $r.evidence.target_ip -ne $address -or
           $r.evidence.path -ne 'bound' -or $r.evidence.address_source -ne 'pinned'){return}
    }elseif($r.code -ne 'agent_inconclusive' -or $r.evidence.path -ne 'physical' -or
        $r.evidence.stage -ne 'tcp_attempt' -or $r.evidence.agent_version -ne '1-xray' -or
        $r.metrics.attempts -ne 1 -or $r.metrics.tx_bytes -ne 0 -or $r.metrics.rx_bytes -ne 0){return}
    @{At=$s.at;EndpointDigest=$digest;DestinationPort=$port;SourcePort=$s.sourcePort;ProcessNumber=$s.processNumber
        AdapterIndex=$s.adapter;Observer=$true}
}
try {
    $match=Get-ObserverMatch
    if(!$match){return [pscustomobject]@{status='no_current_denial'}}
    if($VerifyOnly){return [pscustomobject]@{status='observer_verified';auditRead=$false}}
    & "$PSScriptRoot/Read-DirectBlock.ps1" @match
}catch{
    [pscustomobject]@{status='unavailable'}
}
