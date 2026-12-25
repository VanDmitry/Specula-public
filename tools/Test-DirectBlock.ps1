#requires -Version 7.5
$ErrorActionPreference='Stop'
$now=[datetimeoffset]::UtcNow
$tuple='127.0.0.1|127.0.0.2|8443'
$hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple)))
function Get-WinEvent {
    [CmdletBinding()]
    param($FilterHashtable,$MaxEvents,$ListLog)
    if($ListLog){
        if($ListLog -ne 'Security'){throw 'unexpected log'}
        if($case -eq 'noAccess'){throw [UnauthorizedAccessException]::new()}
        return [pscustomobject]@{IsEnabled=($case -ne 'disabled');RecordCount=5}
    }
    if($FilterHashtable.Id -ne 5157 -or $MaxEvents -ne 257){throw 'bad filter'}
    if($case -eq 'denied'){throw [UnauthorizedAccessException]::new()}
    if($case -eq 'error'){throw 'private_fixture'}
    if($case -eq 'empty'){return}
    $record=[pscustomobject]@{Id=5157;ProviderName='Microsoft-Windows-Security-Auditing';LogName='Security'
        TimeCreated=$now.LocalDateTime;Fields=@{Protocol='6';Direction='%%14593';SourceAddress='127.0.0.1'
        DestAddress='127.0.0.2';SourcePort=38001;DestPort=8443;ProcessID=45;InterfaceIndex=3;Application='\private_fixture\pwsh.exe'
        FilterRTID=327;FilterOrigin='Stealth'}}
    switch($case){
        'wrongAddress' {$record.Fields.DestAddress='127.0.0.3'}
        'wrongLocal' {$record.Fields.SourceAddress='127.0.0.4'}
        'wrongAdapter' {$record.Fields.InterfaceIndex=5}
        'wrongTask' {$record.Fields.ProcessID=51}
        'wrongApp' {$record.Fields.Application='\other.exe'}
        'observer' {$record.Fields.Application='\private_fixture\Programs\Specula-Partner\CLI\Specula.Cli.exe'}
        'otherCopy' {$record.Fields.Application='\private_fixture\Specula.Cli.exe'}
        'notShell' {$record.Fields.Application='\private_fixture\Programs\Specula-Partner\CLI\Specula.Cli.exe'}
        'old' {$record.TimeCreated=$now.AddSeconds(-2).LocalDateTime}
        'wrongPort' {$record.Fields.SourcePort=38002}
        'wrongTarget' {$record.Fields.DestPort=443}
        'alternate' {$record.Fields.DestPort=9443}
        'udp' {$record.Fields.Protocol=17}
        'incoming' {$record.Fields.Direction='%%14592'}
        'unknown' {$record.Fields.FilterOrigin='private_fixture'}
        'rule' {$record.Fields.FilterOrigin=[guid]::NewGuid().ToString('B')}
        'missing' {$record.Fields.Remove('FilterOrigin')}
    }
    $record|Add-Member -MemberType ScriptMethod -Name ToXml -Value {
        $items=foreach($key in $this.Fields.Keys){"<Data Name='$key'>$($this.Fields[$key])</Data>"}
        "<Event><EventData>$($items -join '')</EventData></Event>"
    }
    $record
    if($case -eq 'two'){$record}
    if($case -eq 'limit'){1..256|ForEach-Object {$record}}
}
$count=0
foreach($case in 'valid','alternate','candidate','observer','notShell','notObserver','otherCopy','wrongAddress','wrongLocal','wrongAdapter','wrongTask','wrongApp','old',
    'wrongPort','wrongTarget','udp','incoming','unknown','rule','missing','two','limit','empty','denied','error','noAccess','disabled'){
    $port=if($case -eq 'candidate'){0}else{38001}
    $forObserver=$case -in 'observer','notObserver','otherCopy'
    $target=if($case -eq 'alternate'){9443}else{8443}
    $digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple.Replace('8443',[string]$target))))
    $r=& "$PSScriptRoot/Read-DirectBlock.ps1" -At $now -EndpointDigest $digest -DestinationPort $target -ProcessNumber 45 -SourcePort $port -AdapterIndex 3 -Observer:$forObserver
    $expected=switch($case){
        'candidate' {'candidate'}
        'limit' {'window_overflow'}
        'two' {'ambiguous'}
        'denied' {'access_denied'}
        'noAccess' {'access_denied'}
        'disabled' {'unavailable'}
        'error' {'unavailable'}
        {$_ -in 'valid','alternate','observer','unknown','rule','missing'} {'matched'}
        default {'no_match'}
    }
    if($r.status -ne $expected -or ($r|ConvertTo-Json) -match 'private_fixture|127\.|38001|327'){throw "Mismatch $case $($r.status)"}
    $category=@{valid='stealth';candidate='stealth';unknown='unclassified';rule='rule_reference';missing='unknown'}
    if($category.ContainsKey($case) -and ($r.category -ne $category[$case] -or !$r.adapterMatched -or !$r.filterRecorded)){throw "Category $case"}
    $count++
}
"Passed $count offline audit cases"
