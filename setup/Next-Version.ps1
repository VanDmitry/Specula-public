# Run once for a new engineering delivery, never as part of compilation.
[CmdletBinding(SupportsShouldProcess)]
param([Parameter(Mandatory)][version]$Previous)
$ErrorActionPreference='Stop'
$file=Join-Path $PSScriptRoot 'Release.props'
$text=[IO.File]::ReadAllText($file)
$group=([xml]$text).Project.PropertyGroup
if($group.Version -cne $Previous.ToString(3) -or $Previous.Build -ge 65535 -or $Previous.Revision -ge 0){
    throw 'Check the previous delivery and MSI version limits'
}
$next=[version]::new($Previous.Major,$Previous.Minor,$Previous.Build+1)
if($PSCmdlet.ShouldProcess($file,"Advance to $next and rotate MSI ProductCode")){
    $text=$text.Replace("<Version>$Previous</Version>","<Version>$next</Version>")
    $text=$text.Replace($group.ProductCode,[guid]::NewGuid().ToString('B').ToUpperInvariant())
    [IO.File]::WriteAllText($file,$text)
    $next.ToString()
}
