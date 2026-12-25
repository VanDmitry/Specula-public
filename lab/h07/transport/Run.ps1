param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$env:GOPROXY='off';$env:GOSUMDB='off';$env:GOWORK='off';$env:GOTOOLCHAIN='local'
$env:GOMAXPROCS='2';$env:CGO_ENABLED='0';$env:GOENV='off'
$env:PYTHONDONTWRITEBYTECODE='1';$env:PYTHONUTF8='1'
$src=(Resolve-Path "$PSScriptRoot/../../..").ProviderPath
if(!(Test-Path "$env:NUGET_PACKAGES") -or (Test-Path $Output)){throw 'Use a populated offline package cache and a new output directory'}
$out=(New-Item $Output -ItemType Directory).FullName
Push-Location $out
try {
    git -C $src archive -o "$out/original.zip" f013e0f7421428e414bab01ad015e6b415b1c84a tools/awg-control
    if($LASTEXITCODE){throw 'baseline'}
    Expand-Archive -LiteralPath "$out/original.zip" -DestinationPath "$out/original"
    foreach($side in 'base','candidate'){
        $work=(New-Item "$out/$side" -ItemType Directory).FullName
        $from=if($side -eq 'base'){"$out/original/tools/awg-control"}else{"$src/tools/awg-control"}
        Copy-Item "$from/*.go","$from/go.mod","$from/go.sum","$PSScriptRoot/*.go" $work
        Set-Location $work
        go mod verify
        if($LASTEXITCODE){throw 'modules'}
        $flags=@('-mod=readonly','-tags=original')
        if($side -eq 'candidate'){
            go mod vendor
            if($LASTEXITCODE){throw 'vendor'}
            & "$src/setup/Trace-Awg.ps1" -Directory $work
            $flags=@('-mod=vendor','-tags=h07')
            $dep='github.com/amnezia-vpn/amneziawg-go/v3/device'
            Copy-Item "$PSScriptRoot/engine_test.go.in" "vendor/$dep/h07_test.go"
            go test @flags -count=1 -run '^TestH07TimerAndSuppression$' -v $dep *> "$out/timer.log"
            if($LASTEXITCODE){throw 'timer'}
        }
        go test @flags -count=1 -parallel 4 -run '^Test(Paired|WriteBounds|EngineStamp|RejectBroadenedProfile|TraceBoundary|Incomplete|DatagramsUnchanged)$' -timeout=90s -v . *> "$out/$side.log"
        if($LASTEXITCODE){throw "test $side"}
    }
    Set-Location $PSScriptRoot
    dotnet build Check.csproj --source "$env:NUGET_PACKAGES" -p:NuGetAudit=false -m:1 -nr:false -p:UseSharedCompilation=false
    if($LASTEXITCODE){throw 'reader build'}
    dotnet bin/Debug/net10.0/Specula.Tests.dll $out
    if($LASTEXITCODE){throw 'reader'}
    python compare.py $out
    if($LASTEXITCODE){throw 'compare'}
}finally{Pop-Location}
