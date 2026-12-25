param([Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory)][string]$SourceId,[Parameter(Mandatory)][string]$Wix)
$ErrorActionPreference='Stop'
$release=([xml](Get-Content "$PSScriptRoot/Release.props" -Raw)).Project.PropertyGroup
$version=$release.Version
$product=$release.ProductCode
if ($SourceId -notmatch '^[a-f0-9]{40}$' -or (Test-Path "$Payload/installed.json")) {throw 'Expected a new release tree'}
$items=@(Get-ChildItem -LiteralPath $Payload -Recurse -File | Sort-Object FullName -CaseSensitive -Culture en-US | ForEach-Object {
    [ordered]@{Path=[IO.Path]::GetRelativePath($Payload,$_.FullName); Length=$_.Length; Sha256=(Get-FileHash -LiteralPath $_.FullName).Hash}
})
$info=[ordered]@{Version=$version;ProductCode=$product;Source=$SourceId;Files=$items}
[IO.File]::WriteAllText("$Payload/installed.json",($info|ConvertTo-Json -Depth 5 -Compress))
& "$PSScriptRoot/New-Package.ps1" -Payload $Payload -Output "$Stage/Specula.msi" -Version $version -ProductCode $product -Wix $Wix
[IO.File]::WriteAllText("$Stage/msi.sha256",(Get-FileHash -LiteralPath "$Stage/Specula.msi").Hash)
Copy-Item -LiteralPath "$Payload/installed.json" -Destination "$Stage/installed.json"
