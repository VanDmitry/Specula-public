param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Payload,[Parameter(Mandatory)][string]$Pilot,
    [Parameter(Mandatory)][string]$AwgControl,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceId,[string]$BuiltUtc=[datetime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$version=([xml](Get-Content "$PSScriptRoot/Release.props" -Raw)).Project.PropertyGroup.Version
Push-Location $Source
try {
    if ((dotnet --version) -ne '10.0.404') { throw 'Expected .NET SDK 10.0.404' }
    # Roslyn includes a generated file's source path in its file-local type names.
    # An unstable Specula.Core.dll changes the pinned manifest and breaks repair.
    $sourceRoot = [IO.Path]::TrimEndingDirectorySeparator((Get-Location).ProviderPath)
    if ($sourceRoot.IndexOfAny([char[]]',;=') -ge 0) { throw 'Use an unambiguous MSBuild PathMap root.' }
    $mapping = "-p:PathMap=$sourceRoot=/_/Specula"
    foreach ($pair in @(@('Desktop','Desktop'),@('Cli','CLI'),@('Physical','CLI'))) {
        $extra=@()
        if($pair[0] -eq 'Cli'){$extra=@("-p:AwgControlPath=$AwgControl")}
        $p = "src/Specula.$($pair[0])/Specula.$($pair[0]).csproj"
        dotnet restore $p -r win-x64 -p:PilotRuntime=true --locked-mode -p:NuGetAudit=false -m:1 --disable-build-servers -v:q
        dotnet publish $p -c Release -p:PilotRuntime=true -p:Version=$version -p:PilotBuiltUtc=$BuiltUtc -p:SourceRevisionId=$SourceId -p:EnableSourceControlManagerQueries=false -r win-x64 --self-contained --no-restore -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false $mapping @extra -o "$Payload/$($pair[1])" -m:1 --disable-build-servers -v:q
    }
    if((Get-FileHash -LiteralPath "$Payload/CLI/Specula.AwgControl.exe").Hash -cne
        '9B8A9742DA58F7F7E1549F8CEC09F1095FAE11AFDE691039E0284994D37CFF57'){
        throw 'Missing or untrusted AWG helper in the CLI payload'
    }
    # Staging can be nested under an unrelated Git checkout. Reject its revision.
    foreach($part in 'Desktop/Specula.exe','Desktop/Specula.dll','Desktop/Specula.Pilot.dll',
                      'Desktop/Specula.Core.dll','CLI/Specula.Cli.exe','CLI/Specula.Cli.dll','CLI/Specula.Core.dll',
                      'CLI/Specula.Physical.exe','CLI/Specula.Physical.dll'){
        $metadata=(Get-Item -LiteralPath "$Payload/$part").VersionInfo
        if($metadata.ProductVersion -cne "$version+$SourceId" -or $metadata.FileVersion -cne "$version.0"){
            throw "Application version or source mismatch in $part"
        }
    }
    # Only the listed P6 runtime files. Never copy an entire local application tree.
    $inventory=Get-Content -LiteralPath "$PSScriptRoot/Pilot-Art.sha256"
    if($inventory.Count -ne 185){throw 'Incomplete asset inventory'}
    foreach($row in $inventory){
        if($row -cnotmatch '^[A-F0-9]{64}  (Art|Gauge|PrecisionAssets)/[A-Za-z0-9_./-]+\.(json|png|txt)$' -or
            $row.Contains('..')){throw 'Invalid asset row'}
        $relative=$row.Substring(66)
        $file=Join-Path $Pilot $relative
        $target=Join-Path "$Payload/Desktop" $relative
        if((Get-Item -LiteralPath $file).LinkType){throw 'Linked source'}
        [void][IO.Directory]::CreateDirectory((Split-Path $target))
        [IO.File]::Copy($file,$target,$false)
        if((Get-FileHash -LiteralPath $target).Hash -ne $row.Substring(0,64)){throw "Asset mismatch $relative"}
    }
} finally { Pop-Location }
