param([switch]$SelfContained)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& "$root/setup/Import-Resources.ps1" -DesktopOnly
$folder = if ($SelfContained) { 'win-x64-self-contained' } else { 'win-x64' }
$target = Join-Path $root "artifacts/partner-review-$folder"
$launch = Join-Path $PSScriptRoot 'dotnet.ps1'
$publishArgs = @('-c', 'Release', '-r', 'win-x64', '/p:RestoreLockedMode=true', '-m:1', '--disable-build-servers')
$publishArgs += if ($SelfContained) { '--self-contained' } else { '--no-self-contained' }
$desktopArgs = @('publish', (Join-Path $root 'src/Specula.Desktop/Specula.Desktop.csproj')) + $publishArgs + @('--output', (Join-Path $target 'Desktop'))
& $launch -DotnetArgs $desktopArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$cliArgs = @('publish', (Join-Path $root 'src/Specula.Cli/Specula.Cli.csproj')) + $publishArgs + @('--output', (Join-Path $target 'CLI'))
& $launch -DotnetArgs $cliArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$docsPath = Join-Path $target 'Desktop/docs'
New-Item -ItemType Directory -Force -Path $docsPath | Out-Null
Copy-Item -Path (Join-Path $root 'docs/*.md') -Destination $docsPath -Force
Copy-Item -Path (Join-Path $root 'assets/Pilot/*') -Destination (Join-Path $target 'Desktop') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $root 'README.md'),(Join-Path $root 'LICENSE'),(Join-Path $root 'ASSETS-LICENSE.md') -Destination $target -Force
Copy-Item -LiteralPath (Join-Path $root 'third-party') -Destination $target -Recurse -Force
Copy-Item -LiteralPath (Join-Path $root 'config') -Destination $target -Recurse -Force
Copy-Item -Path (Join-Path $PSScriptRoot 'runtime/*.ps1') -Destination $target -Force

$toolsPath = Join-Path $target 'tools'
New-Item -ItemType Directory -Force -Path $toolsPath | Out-Null
Copy-Item -Path (Join-Path $root 'tools/*.py') -Destination $toolsPath -Force
$archive = Join-Path $root "artifacts/Specula-Partner-review-$folder.zip"
Compress-Archive -Path (Join-Path $target '*') -DestinationPath $archive -Force
Get-FileHash -LiteralPath $archive -Algorithm SHA256
