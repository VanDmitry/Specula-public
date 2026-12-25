# Rebuild from the same Git archive as the observer. No network or SDK downloads.
param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$tool=(Get-Command go.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$directory=Join-Path $Source 'tools/awg-control'
if(!(Test-Path -LiteralPath "$directory/go.sum" -PathType Leaf) -or
   !(Test-Path -LiteralPath "$directory/go.mod" -PathType Leaf) -or
   ![IO.Path]::IsPathFullyQualified($Output) -or (Test-Path -LiteralPath $Output) -or
   $Output.IndexOfAny([char[]]',;=%$') -ge 0){throw 'Expected committed AWG sources and a new local file'}
function Invoke-AwgCompiler([string[]]$Arguments){
    $start=[Diagnostics.ProcessStartInfo]::new($tool)
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $start.WorkingDirectory=$directory
    $start.RedirectStandardOutput=$true
    $settings=@{GOENV='off';GOFLAGS='';GOWORK='off';GOPROXY='off';GOSUMDB='off';GOTOOLCHAIN='local'
        GOOS='windows';GOARCH='amd64';GOAMD64='v1';CGO_ENABLED='0';GOMAXPROCS='2'}
    foreach($name in $settings.Keys){$start.Environment[$name]=$settings[$name]}
    foreach($item in $Arguments){$start.ArgumentList.Add($item)}
    $process=[Diagnostics.Process]::Start($start)
    try{
        $result=$process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        if($process.ExitCode -ne 0){throw 'AWG toolchain failed'}
        $result.Trim()
    }finally{$process.Dispose()}
}
if((Invoke-AwgCompiler @('version')) -cne 'go version go1.27.5 windows/amd64'){throw 'Expected Go 1.27.5 windows/amd64'}
if((Invoke-AwgCompiler @('mod','verify')) -cne 'all modules verified'){throw 'AWG module verification failed'}
$scratch=Join-Path ([IO.Path]::GetDirectoryName($Output)) ('h07-build-'+[Guid]::NewGuid().ToString('N'))
$created=New-Item -ItemType Directory -Path $scratch -ErrorAction Stop
try {
    Copy-Item -Path "$directory/*.go","$directory/go.mod","$directory/go.sum" -Destination $scratch
    $directory=$scratch
    [void](Invoke-AwgCompiler @('mod','vendor'))
    & "$PSScriptRoot/Trace-Awg.ps1" -Directory $scratch
    [void](Invoke-AwgCompiler @('build','-trimpath','-buildvcs=false','-mod=vendor','-o',$Output,'.'))
} finally {
    $expected=[IO.Path]::GetFullPath($scratch)
    if ($created.FullName -ceq $expected -and (Resolve-Path -LiteralPath $scratch).ProviderPath -ceq $expected -and
        [IO.Path]::GetFileName($expected) -cmatch '^h07-build-[a-f0-9]{32}$' -and !(Get-Item -LiteralPath $scratch).LinkType) {
        Remove-Item -LiteralPath $expected -Recurse -Force
    }
}
if((Get-Item -LiteralPath $Output).LinkType -or
    (Get-FileHash -LiteralPath $Output).Hash -cne '9B8A9742DA58F7F7E1549F8CEC09F1095FAE11AFDE691039E0284994D37CFF57'){
    throw 'AWG executable differs from the verified offline build'
}
