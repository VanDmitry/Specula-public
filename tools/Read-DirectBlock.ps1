#requires -Version 7.5
# Read only the existing audit window. Do not start a trace or change policy.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][datetimeoffset]$At,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$EndpointDigest,
    [ValidateRange(0,65535)][int]$SourcePort=0,
    [ValidateRange(1,65535)][int]$DestinationPort=8443,
    [ValidateRange(0,2147483647)][int]$ProcessNumber=0,
    [ValidateRange(0,2147483647)][int]$AdapterIndex=0,
    [switch]$Observer
)
$ErrorActionPreference='Stop'
$applicationPattern=if($Observer){'\\Programs\\Specula-Partner\\CLI\\Specula\.Cli\.exe$'}else{'\\pwsh\.exe$'}
function Get-BlockCategory([string]$Origin){
    if(!$Origin -or $Origin -in '-','Unknown','%%0'){return 'unknown'}
    $id=[guid]::Empty
    if([guid]::TryParse($Origin,[ref]$id) -and $id -ne [guid]::Empty){return 'rule_reference'}
    switch($Origin){
        'Stealth' {'stealth'}
        'Quarantine Default' {'quarantine'}
        'Boot Time Default' {'boot_default'}
        'Windows Service Hardening Default' {'service_default'}
        'Query User Default' {'query_default'}
        default {'unclassified'}
    }
}
function Read-BlockMatch($Record){
    if($Record.Id -ne 5157 -or $Record.ProviderName -cne 'Microsoft-Windows-Security-Auditing' -or
       $Record.LogName -cne 'Security' -or !$Record.TimeCreated -or
       [Math]::Abs(([datetimeoffset]$Record.TimeCreated-$At).TotalMilliseconds) -gt 1000){return}
    $xml=[xml]$Record.ToXml()
    $data=@{}
    foreach($item in $xml.Event.EventData.Data){
        $key=$item.GetAttribute('Name')
        if(!$key -or $data.ContainsKey($key)){throw 'Invalid event schema'}
        $data[$key]=$item.InnerText
    }
    if($data.Protocol -ne '6' -or $data.Direction -ne '%%14593' -or $data.DestPort -ne [string]$DestinationPort -or
        $data.Application -notmatch $applicationPattern -or $data.SourcePort -notmatch '^[1-9][0-9]{0,4}$' -or
        [int]$data.SourcePort -gt 65535 -or ($SourcePort -and [int]$data.SourcePort -ne $SourcePort) -or
        ($ProcessNumber -and [int]$data.ProcessID -ne $ProcessNumber)){return}
    $tuple="$($data.SourceAddress)|$($data.DestAddress)|$DestinationPort"
    $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple)))
    if($digest -ne $EndpointDigest){return}
    $adapter=$AdapterIndex -gt 0 -and $data.InterfaceIndex -match '^[1-9][0-9]*$'
    if($adapter -and [int]$data.InterfaceIndex -ne $AdapterIndex){return}
    [pscustomobject]@{category=Get-BlockCategory $data.FilterOrigin;adapterMatched=$adapter
        tupleMatched=($SourcePort -gt 0 -and $ProcessNumber -gt 0);filterRecorded=($data.FilterRTID -match '^[1-9][0-9]*$')}
}
try {
    # A filtered query may report no matches even if the channel is inaccessible.
    $log=Get-WinEvent -ListLog Security -ErrorAction Stop
    if(!$log.IsEnabled -or $null -eq $log.RecordCount){return [pscustomobject]@{status='unavailable'}}
    $filter=@{LogName='Security';ProviderName='Microsoft-Windows-Security-Auditing';Id=5157
        StartTime=$At.UtcDateTime.AddSeconds(-1);EndTime=$At.UtcDateTime.AddSeconds(1)}
    $events=@(Get-WinEvent -FilterHashtable $filter -MaxEvents 257 -ErrorAction Stop)
    if($events.Count -gt 256){return [pscustomobject]@{status='window_overflow'}}
    $matchesFound=@(foreach($entry in $events){Read-BlockMatch $entry})
    if($matchesFound.Count -eq 1){
        $one=$matchesFound[0]
        $status=if($one.tupleMatched){'matched'}else{'candidate'}
        return [pscustomobject]@{status=$status;category=$one.category;adapterMatched=$one.adapterMatched
            filterRecorded=$one.filterRecorded}
    }
    $status=if($matchesFound.Count){'ambiguous'}else{'no_match'}
}catch{
    $status=if($_.Exception -is [UnauthorizedAccessException] -or $_.FullyQualifiedErrorId -match 'NoAccess|UnauthorizedAccess'){
        'access_denied'
    }elseif($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound,*'){'no_match'}else{'unavailable'}
}
[pscustomobject]@{status=$status}
