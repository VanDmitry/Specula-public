#requires -Version 7.5
$ErrorActionPreference='Stop'
$now=[datetimeoffset]::UtcNow
$local=[Environment]::GetFolderPath('LocalApplicationData')
$app=Join-Path $local 'Programs\Specula-Partner\CLI\Specula.Cli.exe'
$tuple='127.0.0.1|127.0.0.2|8443'
$digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple)))
function Get-Item($LiteralPath){[pscustomobject]@{Length=310;Attributes=[IO.FileAttributes]::Normal}}
function Get-ChildItem($LiteralPath,[switch]$File,$Filter){
    [pscustomobject]@{FullName='fixture';Attributes=[IO.FileAttributes]::Normal}
}
function Get-Process($Id){
    [pscustomobject]@{Path=$(if($case -eq 'foreign'){'other'}else{$app})
        StartTime=$(if($case -eq 'reused'){$now.AddSeconds(5)}else{$now.AddMinutes(-20)})}
}
function Get-Content($LiteralPath,[switch]$Raw,$Tail){
    if($LiteralPath -like '*-denial.json'){return ($point|ConvertTo-Json -Compress)}
    if($LiteralPath -like '*settings.local.json'){
        return (@{direct=@{sourceAddress='127.0.0.1';connectAddress='127.0.0.2';interfaceIndex=3}
            xrayBinding=$true;ssh=@{host='127.0.0.2'}}|ConvertTo-Json -Compress)
    }
    if($LiteralPath -ne 'fixture'){throw 'unexpected file'}
    $row|ConvertTo-Json -Compress
    if($case -eq 'duplicate'){$row|ConvertTo-Json -Compress}
    if($case -eq 'newer'){$row.round=[guid]::NewGuid();$row|ConvertTo-Json -Compress}
}
function Get-WinEvent {$script:reads++;throw 'unexpected audit read'}
$script:reads=0
foreach($case in 'valid','foreign','reused','expired','future','digest','duplicate','newer','wrongAdapter','wrongTime','otherError','wrongTarget'){
    $point=@{at=$now.AddSeconds(-2);round=[guid]::NewGuid();digest=$digest;processNumber=45;adapter=3;sourcePort=38001}
    $row=@{at=$now.AddSeconds(-3);completedAt=$now;round=$point.round;source='direct';kind='measurement'
        state='unavailable';code='probe_error';evidence=@{path='bound';address_source='pinned';exception_type='SocketException'
            target_ip='127.0.0.2';port='8443';interface_index='3'}}
    switch($case){
        'expired' {$point.at=$now.AddMinutes(-11);$row.at=$point.at}
        'future' {$point.at=$now.AddMinutes(2);$row.completedAt=$point.at}
        'digest' {$point.digest='0'*64}
        'wrongAdapter' {$row.evidence.interface_index='4'}
        'wrongTime' {$row.completedAt=$row.at}
        'otherError' {$row.evidence.exception_type='IOException'}
        'wrongTarget' {$row.evidence.target_ip='127.0.0.3'}
    }
    $r=& "$PSScriptRoot/Read-ObserverDenial.ps1" -VerifyOnly:($case -eq 'valid')
    $expected=if($case -eq 'valid'){'observer_verified'}else{'no_current_denial'}
    if($r.status -ne $expected -or $script:reads -ne 0){throw "Mismatch $case $($r.status)"}
}
$case='alternate'
$point.destinationPort=9443
$point.digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($tuple.Replace('8443','9443'))))
$row.source='xray-new'
$row.code='agent_inconclusive'
$row.metrics=@{attempts=1;tx_bytes=0;rx_bytes=0}
$row.evidence=@{path='physical';stage='tcp_attempt';agent_version='1-xray';interface_index='3';exception_type='SocketException'}
foreach($target in 9443,9444){
    $point.destinationPort=$target
    $r=& "$PSScriptRoot/Read-ObserverDenial.ps1" -Channel xray -VerifyOnly
    $expected=if($target -eq 9443){'observer_verified'}else{'no_current_denial'}
    if($r.status -ne $expected -or $script:reads){throw 'Xray destination mismatch'}
}
'Passed 14 observer correlation cases without audit access'
