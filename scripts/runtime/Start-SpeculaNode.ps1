[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Inspect','FirstRun','EnableLogon','DisableLogon','Verify')]
    [string]$Action = 'Inspect',
    [string]$Package = $PSScriptRoot
)
$ErrorActionPreference = 'Stop'
if ($env:SPECULA_HOME) { throw 'Use the standard user environment, without SPECULA_HOME.' }
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Specula-Partner'
$desktop = Join-Path $Package 'Desktop\Specula.exe'
$cli = Join-Path $Package 'CLI\Specula.Cli.exe'
$who = [Security.Principal.WindowsIdentity]::GetCurrent()
$name = "Specula Partner $($who.User.Value)"
$tasks = @(Get-ScheduledTask -ErrorAction Stop | Where-Object TaskName -like '*Specula*')
$processes = @(Get-Process -Name 'Specula','Specula.Cli' -ErrorAction SilentlyContinue)
$other = @($tasks | Where-Object TaskName -ne $name)
$mine = @($tasks | Where-Object TaskName -eq $name)
if ($Action -eq 'Inspect') {
    [PSCustomObject]@{
        Computer = $env:COMPUTERNAME
        Root = $root
        Processes = $processes.Id -join ','
        Tasks = $tasks.TaskName -join ','
        ExistingJournal = Test-Path (Join-Path $root 'journal')
        ExistingSettings = Test-Path (Join-Path $root 'settings.local.json')
        ExistingNode = Test-Path (Join-Path $root 'state\node.json')
    }
    & (Join-Path $PSScriptRoot 'Get-SpeculaInventory.ps1') -Root $root
    return
}
if (!(Test-Path $desktop) -or !(Test-Path $cli)) { throw 'Extract the whole package to a permanent directory.' }
$desktop = (Resolve-Path $desktop).Path
if ($Action -eq 'Verify') {
    $status = & $cli runtime status | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $status.mode -ne 'running') { throw 'Check participation and runtime status.' }
    $start = [DateTimeOffset]::UtcNow
    $config = Get-Content -Raw (Join-Path $root 'settings.local.json') | ConvertFrom-Json
    $limit = $start.AddSeconds([Math]::Max(240, $config.controlIntervalSeconds * 2 + 60))
    while ([DateTimeOffset]::UtcNow -lt $limit) {
        $path = Join-Path $root ('journal\specula-{0:yyyy-MM-dd}.jsonl' -f [DateTime]::UtcNow)
        if (Test-Path $path) {
            foreach ($line in Get-Content -LiteralPath $path -Tail 100) {
                try { $row = $line | ConvertFrom-Json -ErrorAction Stop } catch { continue }
                if ($row.kind -eq 'measurement' -and $row.source -eq 'windows' -and $row.state -eq 'healthy' -and
                    $row.evidence.nodeId -eq $status.identity.nodeId -and $row.evidence.collectionSessionId -and
                    $row.completedAt -and [DateTimeOffset]$row.completedAt -gt $start -and
                    [DateTimeOffset]$row.completedAt -le [DateTimeOffset]::UtcNow.AddSeconds(5)) {
                    $row | Select-Object id,at,completedAt,code,@{n='session';e={$_.evidence.collectionSessionId}}
                    return
                }
            }
        }
        Start-Sleep -Seconds 3
    }
    throw 'No new completed Windows sample within the window.'
}
if ($Action -eq 'DisableLogon') {
    if ($mine.Count -ne 1 -or $mine[0].Actions.Execute -ne $desktop) { throw 'Task does not match package.' }
    if ($PSCmdlet.ShouldProcess($name,'Unregister logon trigger')) {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
    }
    return
}
if ($other.Count -gt 0) { throw 'Existing Specula task. Use an isolated Windows account.' }
if ($Action -eq 'FirstRun') {
    if ($processes.Count -or (Test-Path (Join-Path $root 'journal')) -or
        (Test-Path (Join-Path $root 'settings.local.json'))) { throw 'Existing installation. Inspect before migration.' }
    if ($PSCmdlet.ShouldProcess($desktop,'Open local consent dialog')) {
        Start-Process -FilePath $desktop
    }
    return
}
$status = & $cli runtime status | ConvertFrom-Json
if ($LASTEXITCODE -or $status.mode -ne 'running' -or $status.consent.status -ne 'accepted') {
    throw 'Finish the local participation dialog first.'
}
if ($mine.Count) { throw 'Task already exists. Inspect it before changing the deployment.' }
$actionSpec = New-ScheduledTaskAction -Execute $desktop -Argument '--watch' -WorkingDirectory $Package
$logon = New-ScheduledTaskTrigger -AtLogOn -User $who.Name
$repeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(15) -RepetitionInterval (New-TimeSpan -Minutes 15)
$principal = New-ScheduledTaskPrincipal -UserId $who.Name -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
if ($PSCmdlet.ShouldProcess($name,'Register interactive logon trigger')) {
    Register-ScheduledTask -TaskName $name -Principal $principal -Action $actionSpec -Trigger @($logon,$repeat) -Settings $settings
}
