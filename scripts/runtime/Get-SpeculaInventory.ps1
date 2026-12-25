[CmdletBinding()]
param([string]$Root = (Join-Path $env:LOCALAPPDATA 'Specula-Partner'))

$ErrorActionPreference = 'Stop'
$target = Join-Path $Root 'operations'
New-Item -ItemType Directory -Force -Path $target | Out-Null
$windows = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$registry = @(
    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
$software = @(Get-ItemProperty $registry -ErrorAction SilentlyContinue |
    Where-Object DisplayName | Select-Object DisplayName,DisplayVersion | Sort-Object DisplayName,DisplayVersion -Unique)
$store = $null
try { $store = @(Get-AppxPackage -ErrorAction Stop | Select-Object Name,@{n='Version';e={$_.Version.ToString()}}) }
catch { Write-Warning 'Appx inventory unavailable in this session' }
$tools = [ordered]@{}
foreach ($name in 'git','dotnet','codex','pwsh','powershell','ssh','curl.exe','ping.exe','tracert.exe','nslookup.exe','schtasks.exe','wevtutil.exe','Get-NetAdapter','Get-NetIPAddress','Register-ScheduledTask') {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue | Select-Object -First 1
    $tools[$name] = if (!$cmd) { $null } elseif ($name -in 'codex','git','pwsh') {
        try { (& $cmd --version 2>$null | Select-Object -First 1) } catch { 'version unavailable' }
    } else { [string]$cmd.Version }
}
$vpn = 'VPN|Amnezia|WireGuard|Tailscale|Outline|Hiddify|Clash|Xray|v2ray|sing-box|OpenConnect|FortiClient'
$report = [ordered]@{
    schema = 1
    host = $env:COMPUTERNAME
    atUtc = [DateTimeOffset]::UtcNow.ToString('o')
    windows = "$([Environment]::OSVersion.Version) $($windows.EditionID) $($windows.DisplayVersion) $($windows.CurrentBuild).$($windows.UBR)"
    architecture = $env:PROCESSOR_ARCHITECTURE
    powershell = $PSVersionTable.PSVersion.ToString()
    tools = $tools
    dotnetSdks = if ($tools.dotnet) { @(dotnet --list-sdks | ForEach-Object { ($_ -split ' \[')[0] }) }
    dotnetRuntimes = if ($tools.dotnet) { @(dotnet --list-runtimes | ForEach-Object { ($_ -split ' \[')[0] }) }
    vpnClients = @($software | Where-Object DisplayName -Match $vpn) + @($store | Where-Object Name -Match $vpn)
    codexDesktop = @($store | Where-Object Name -Match 'Codex|ChatGPT')
    installed = $software
    appx = $store
}
$path = Join-Path $target 'inventory.local.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $path -Encoding UTF8
Write-Output $path
