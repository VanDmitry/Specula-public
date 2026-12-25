#requires -Version 7.5
param([Parameter(Mandatory)][string]$Out,[Parameter(Mandatory)][string]$Wix,[switch]$Offline)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$repo=Split-Path -Parent $PSScriptRoot
$Out=[IO.Path]::GetFullPath($Out)
$Wix=(Resolve-Path -LiteralPath $Wix).Path
if ($Out -notmatch '^[A-Za-z]:[\\/]' -or (Test-Path -LiteralPath $Out)) {throw 'Use a new local staging directory'}
$head=git -C $repo rev-parse --verify HEAD
$baseline=$head
$built=[DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
& "$PSScriptRoot/Import-Resources.ps1"
$Pilot=Join-Path $repo "assets/Pilot"
$Initium=Join-Path $repo "assets/Initium"
$art="$Out/initium"
if (git -C $repo status --porcelain --untracked-files=all -- assets src global.json Directory.Build.props setup tools/awg-control) {throw 'Commit changes first'}
if ((& $Wix --version) -notmatch '^4\.0\.6\+') {throw 'WiX CLI 4.0.6 required'}
$tool=Join-Path (Split-Path $Wix) '.store/wix/4.0.6/wix/4.0.6/wix.4.0.6.nupkg'
$toolHash=(Get-FileHash -LiteralPath $tool).Hash
if($toolHash -ne 'A94DD42AE1FB56B32DA180E2173CEDA4F0D10B4C8871C5EE59ECB502131A1EB6'){throw 'Unexpected WiX tool source'}
$src="$Out/source"
$stage="$Out/stage"
$payload="$Out/payload"
$delivery="$Out/delivery"
New-Item -ItemType Directory -Path $stage,$delivery|Out-Null
git -C $repo archive -o "$Out/source.zip" $head -- src setup tools/awg-control Directory.Build.props global.json
Expand-Archive "$Out/source.zip" -DestinationPath $src
if($Offline){ [IO.File]::WriteAllText("$src/NuGet.Config",'<configuration><packageSources><clear/></packageSources></configuration>') }
Push-Location $src
try{
    & ./setup/Prepare-Art.ps1 -VerifyOnly -Out $Initium
    Copy-Item -LiteralPath $Initium -Destination $art -Recurse
    & ./setup/Prepare-Art.ps1 -VerifyOnly -Out $art
    $awg="$Out/Specula.AwgControl.exe"
    & ./setup/Build-Awg.ps1 -Source $src -Output $awg
    & ./setup/Publish-App.ps1 -Source $src -Payload $payload -Pilot $Pilot -SourceId $head -BuiltUtc $built -AwgControl $awg
    & ./setup/Stage.ps1 -Payload $payload -Stage $stage -SourceId $baseline -Wix $Wix
    $proj='setup/Shell/Setup.csproj'
    dotnet restore $proj --locked-mode -p:NuGetAudit=false -p:Stage=$stage -p:InitiumArt=$art -m:1 --disable-build-servers -v:q
    dotnet publish $proj -c Release -r win-x64 --no-restore -p:Stage=$stage -p:InitiumArt=$art -p:BuildUtc=$built -p:SetupRevision=$head -p:SourceRevisionId=$head -p:EnableSourceControlManagerQueries=false -p:UseSharedCompilation=false -o "$Out/check" -m:1 --disable-build-servers -v:q
    if(@(Get-ChildItem "$Out/check" -Force).Count -ne 1){throw 'Expected one EXE'}
    $exe="$Out/check/SPECULA-Setup.exe"
    dotnet build setup/Tests/Tests.csproj -c Release -p:InitiumArt=$art -p:BuildUtc=$built -p:SetupRevision=$head -p:SourceRevisionId=$head -p:EnableSourceControlManagerQueries=false -p:NuGetAudit=false -p:UseSharedCompilation=false -m:1 --disable-build-servers -v:q
    dotnet setup/Tests/bin/Release/net10.0-windows10.0.19041.0/Tests.dll $payload $exe "$stage/Specula.msi" | Tee-Object "$Out/tests.txt"
    & ./setup/Verify-Msi.ps1 -Path "$stage/Specula.msi" -Manifest "$stage/installed.json"
    $version=(Get-Content "$stage/installed.json" -Raw|ConvertFrom-Json).Version
    $meta=(Get-Item $exe).VersionInfo
    if($meta.ProductVersion -cne $version -or $meta.FileVersion -cne "$version.0"){throw 'EXE version mismatch'}
    $attestation=[ordered]@{
        version=$version;builtUtc=$built;initium=(Get-FileHash ./setup/Initium-Art.sha256).Hash
        source=$head;application=$baseline;assets=(Get-FileHash ./setup/Pilot-Art.sha256).Hash;architecture='win-x64';sdk=(dotnet --version);
        tool=(& $Wix --version);toolSource=$toolHash;manifest=(Get-FileHash "$stage/installed.json").Hash;
        msi=(Get-FileHash "$stage/Specula.msi").Hash;file="SPECULA-Partner-Setup-$version.exe";sha256=(Get-FileHash $exe).Hash
        awg=(Get-FileHash -LiteralPath "$payload/CLI/Specula.AwgControl.exe").Hash
        status='partner-engineering-only';signed=$false
    }
    $attestation|ConvertTo-Json|Set-Content "$Out/build.json" -Encoding utf8NoBOM
    $releaseExe=Join-Path $delivery $attestation.file
    Copy-Item -LiteralPath $exe -Destination $releaseExe
    if((Get-FileHash -LiteralPath $releaseExe).Hash -ne $attestation.sha256){ throw 'Delivery hash' }
    Copy-Item -LiteralPath "$repo/LICENSE","$repo/ASSETS-LICENSE.md","$repo/third-party","$repo/docs/DEPENDENCIES.md" -Destination $delivery -Recurse
    $attestation
}finally{Pop-Location}
