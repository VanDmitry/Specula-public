#Requires -Version 7.5
param([Parameter(Mandatory)][string]$Path,[Parameter(Mandatory)][string]$Manifest)
$ErrorActionPreference='Stop'
$manifestData=Get-Content -LiteralPath $Manifest -Raw |ConvertFrom-Json
$msi=New-Object -ComObject WindowsInstaller.Installer
$db=$msi.OpenDatabase([IO.Path]::GetFullPath($Path),0)
function Read-InstallerRows([string]$query) {
    $v=$db.OpenView($query)
    $null=$v.Execute()
    try {while($row=$v.Fetch()) { $row }} finally {$null=$v.Close()}
}
$tables=@(Read-InstallerRows 'SELECT `Name` FROM `_Tables`'|ForEach-Object {$_.StringData(1)})
foreach($t in 'ServiceInstall','ServiceControl','Environment','ODBCDriver','RemoveRegistry','IniFile','SelfReg','AppId','Class','TypeLib'){
    if($t -in $tables){throw "Unexpected table $t"}
}
$properties=@{}
Read-InstallerRows 'SELECT `Property`,`Value` FROM `Property`'|ForEach-Object {$properties[$_.StringData(1)]=$_.StringData(2)}
if($properties.ALLUSERS -or $properties.ProductCode -ne $manifestData.ProductCode -or $properties.ProductVersion -ne $manifestData.Version -or
   $properties.REBOOT -ne 'ReallySuppress' -or $properties.MSIRESTARTMANAGERCONTROL -ne 'DisableShutdown'){throw 'Unexpected context'}
$files=@(Read-InstallerRows 'SELECT `File` FROM `File`')
$media=@(Read-InstallerRows 'SELECT `Cabinet` FROM `Media`')
$shortcuts=@(Read-InstallerRows 'SELECT `Directory_`,`Target`,`Icon_`,`WkDir`,`Name` FROM `Shortcut`')
if($files.Count -ne ($manifestData.Files.Count+1) -or $media.Count -ne 1 -or $media[0].StringData(1) -notlike '#*' -or $shortcuts.Count -ne 2){throw 'Payload'}
$launcher=@(Read-InstallerRows 'SELECT `File`,`Component_` FROM `File` WHERE `FileName` = ''Specula.exe''')
if($launcher.Count -ne 1 -or $properties.ARPPRODUCTICON -ne 'Specula.ico'){throw 'Launcher identity'}
$working=@(Read-InstallerRows 'SELECT `Component`,`Directory_` FROM `Component`'|Where-Object {$_.StringData(1) -eq $launcher[0].StringData(2)})
if($working.Count -ne 1 -or (Compare-Object @('DesktopFolder','ProgramMenuFolder') @($shortcuts|ForEach-Object {$_.StringData(1)}))){throw 'Shortcut destinations'}
foreach($link in $shortcuts){
 if($link.StringData(2) -ne ('[#'+$launcher[0].StringData(1)+']') -or $link.StringData(3) -ne 'Specula.ico' -or
    $link.StringData(4) -ne $working[0].StringData(2) -or $link.StringData(5) -notmatch '(^|\|)SPECULA Partner$'){throw 'Shortcut target'}
}
$reg=@(Read-InstallerRows 'SELECT `Root`,`Key`,`Name`,`Value` FROM `Registry`')
if($reg.Count -lt 3){throw 'Registry'}
$found=$false
foreach($r in $reg){
 if($r.IntegerData(1) -ne 1 -or $r.StringData(2) -notin @('Software\Specula-Partner\Setup','Software\Specula-Partner\Setup\Components')){throw 'Not private HKCU'}
 if($r.StringData(3) -eq 'ManifestHash'){$found=$r.StringData(4) -ceq (Get-FileHash $Manifest).Hash}
}
if(!$found){throw 'Missing manifest pin'}
$actions=@(Read-InstallerRows 'SELECT `Type` FROM `CustomAction`')
if($actions.Count -ne 1 -or $actions[0].IntegerData(1) -ne 19){throw 'Unexpected custom action'}
$seq=@{}
Read-InstallerRows 'SELECT `Action`,`Sequence` FROM `InstallExecuteSequence`'|ForEach-Object {$seq[$_.StringData(1)]=$_.IntegerData(2)}
if(!($seq.InstallInitialize -lt $seq.RemoveExistingProducts -and $seq.RemoveExistingProducts -lt $seq.InstallFiles -and $seq.InstallFiles -lt $seq.InstallFinalize)){throw 'Invalid rollback boundary'}
"Read-only MSI audit. Files $($files.Count), HKCU $($reg.Count), two user shortcuts with Iris, one internal CAB."
