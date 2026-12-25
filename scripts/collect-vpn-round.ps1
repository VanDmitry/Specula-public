param(
    [Parameter(Mandatory)][string]$Config,
    [Parameter(Mandatory)][string]$Data,
    [Parameter(Mandatory)][string]$Cli
)

$ErrorActionPreference = 'Stop'
$settings = Get-Content -Raw -LiteralPath $Config | ConvertFrom-Json
if (-not $settings.dnsName) { throw 'Укажите dnsName в конфигурации Specula.' }
$addresses = @(Resolve-DnsName -Name $settings.dnsName -DnsOnly -Type A |
    Where-Object Type -eq A | Select-Object -ExpandProperty IPAddress -Unique)
if ($addresses.Count -ne 1) { throw 'DNS-имя VPN должно возвращать ровно один IPv4-адрес.' }

foreach ($profile in @($settings.amneziaWg, $settings.xray)) {
    if ($null -ne $profile) {
        $profile.destination = $addresses[0]
        $profile.expectedAddress = $addresses[0]
    }
}

$run = New-Item -Path $Data -ItemType Directory
$snapshot = Join-Path $run.FullName 'run.local.json'
$settings | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $snapshot -Encoding UTF8
Write-Output ("VPN IPv4 {0} → {1}" -f $settings.dnsName, $addresses[0])
& $Cli collect --once --config $snapshot --data (Join-Path $run.FullName 'journal')
exit $LASTEXITCODE
