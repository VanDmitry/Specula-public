param([Parameter(ValueFromRemainingArguments)][string[]]$DotnetArgs)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$storage = Join-Path $root '.tooling'
$env:DOTNET_CLI_HOME = Join-Path $storage 'cli-home'
$env:NUGET_PACKAGES = Join-Path $storage 'packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$sdk = Join-Path $storage 'dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk)) { $sdk = 'dotnet' }
& $sdk @DotnetArgs
exit $LASTEXITCODE
