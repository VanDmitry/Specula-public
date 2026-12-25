#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$')][string]$Version,
    [Parameter(Mandatory)][string]$ProductCode,
    [Parameter(Mandatory)][string]$Wix
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
foreach ($path in $Payload, $Output, $Wix) {
    if (![IO.Path]::IsPathFullyQualified($path) -or $path -notmatch '^[A-Za-z]:[\\/]' -or $path.Substring(2).Contains(':')) {
        throw 'Use an absolute local path for each input and the MSI.'
    }
}
$Payload = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Payload))
$Output = [IO.Path]::GetFullPath($Output)
$Wix = [IO.Path]::GetFullPath($Wix)
$versionParts = [version]$Version
$product = [guid]::ParseExact($ProductCode, 'B')
# Constant product family. A release must have a unique ProductCode and higher three-part version.
$upgrade = '{CCFC0F7B-B969-5F79-B47D-FCE872CD69E4}'
if ($product -eq [guid]::Empty -or $product -eq [guid]$upgrade -or $versionParts.Major -gt 255 -or
    $versionParts.Minor -gt 255 -or $versionParts.Build -gt 65535) { throw 'Invalid MSI identity.' }
$ProductCode = $product.ToString('B').ToUpperInvariant()
if ([IO.Path]::GetExtension($Output) -ine '.msi' -or (Test-Path -LiteralPath $Output) -or
    $Output.StartsWith($Payload + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Use a new MSI path outside the payload.' }
$toolVersion = & $Wix --version
if ($LASTEXITCODE -ne 0 -or $toolVersion -notmatch '^4\.0\.6(\+|$)') { throw 'WiX CLI 4.0.6 required.' }
foreach ($essential in 'Desktop\Specula.exe', 'CLI\Specula.Cli.exe', 'installed.json') {
    if (![IO.File]::Exists((Join-Path $Payload $essential))) { throw "Missing $essential" }
}

# Enumerate a private publish directory, never a project, profile, or shared cache.
$files = [Collections.Generic.List[string]]::new()
$directories = [Collections.Generic.List[string]]::new()
$pending = [Collections.Generic.Queue[string]]::new()
$pending.Enqueue($Payload)
while ($pending.Count -gt 0) {
    $path = $pending.Dequeue()
    $attributes = [IO.File]::GetAttributes($path)
    if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked payloads are not supported.' }
    $relative = [IO.Path]::GetRelativePath($Payload, $path)
    if ($relative -ne '.' -and ($relative -notmatch '^(Desktop\\|CLI\\|Desktop$|CLI$|installed\.json$)' -or
        $relative -match '[\x00-\x1F\[\]$!]' -or $relative -match '(?i)(\.local\.json|\.jsonl|\.pem|\.pfx|\.key|\.ovpn)$')) {
        throw 'Unexpected content in the publish directory.'
    }
    if ($attributes -band [IO.FileAttributes]::Directory) {
        if ($relative -ne '.') { $directories.Add($relative) }
        foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($path)) { $pending.Enqueue($child) }
    } else { $files.Add($relative) }
}
$files.Sort([StringComparer]::OrdinalIgnoreCase)
$directories.Sort([StringComparer]::OrdinalIgnoreCase)
function Get-SpeculaId([string]$Relative) {
    $bytes = [Text.Encoding]::UTF8.GetBytes('Specula.partner.x64/' + $Relative.ToUpperInvariant())
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).Substring(0,32)
}
function Get-SpeculaDirectory([string]$Relative) {
    $parent = [IO.Path]::GetDirectoryName($Relative)
    if (!$parent) { return 'speculaHome' }
    'dir' + (Get-SpeculaId $parent)
}
function Escape-SpeculaXml([string]$Value) { [Security.SecurityElement]::Escape($Value) }

$rows = [Text.StringBuilder]::new()
$remove = [Text.StringBuilder]::new()
$manifestHash = (Get-FileHash -LiteralPath (Join-Path $Payload 'installed.json') -Algorithm SHA256).Hash
foreach ($relative in $directories) {
    $id = 'dir' + (Get-SpeculaId $relative)
    $parent = Get-SpeculaDirectory $relative
    $name = Escape-SpeculaXml ([IO.Path]::GetFileName($relative))
    [void]$rows.AppendLine("<DirectoryRef Id=""$parent""><Directory Id=""$id"" Name=""$name"" /></DirectoryRef>")
    [void]$remove.AppendLine("<RemoveFolder Id=""r$id"" Directory=""$id"" On=""uninstall"" />")
}
$targetId = 'file' + (Get-SpeculaId 'Desktop\Specula.exe')
$targetDirectory = Get-SpeculaDirectory 'Desktop\Specula.exe'
foreach ($relative in $files) {
    $hash = Get-SpeculaId $relative
    $guid = [guid]::ParseExact($hash,'N').ToString('B')
    $parent = Get-SpeculaDirectory $relative
    $src = Escape-SpeculaXml $relative
    # WiX per-user components use a per-user registry key path. No self-repair by shortcut.
    [void]$rows.AppendLine(@"
    <Component Id="c$hash" Guid="$guid" Directory="$parent">
      <RegistryValue Root="HKCU" Key="Software\Specula-Partner\Setup\Components" Name="$hash" Value="1" Type="integer" KeyPath="yes" />
      <File Id="file$hash" Source="!(bindpath.Payload)\$src" />
    </Component>
"@)
}
$components = ($files | ForEach-Object { '<ComponentRef Id="c' + (Get-SpeculaId $_) + '" />' }) -join [Environment]::NewLine
$iconPath = Escape-SpeculaXml ([IO.Path]::GetFullPath("$PSScriptRoot/../src/Specula.Desktop/Iris/iris-running.ico"))
$source = @"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Name="SPECULA Partner" Manufacturer="Specula" Language="1033" Version="$Version" ProductCode="$ProductCode"
           UpgradeCode="$upgrade" Scope="perUser" InstallerVersion="500" Compressed="yes">
    <SummaryInformation Description="SPECULA x64" />
    <MajorUpgrade Schedule="afterInstallInitialize" DowngradeErrorMessage="A newer SPECULA is already installed." />
    <Upgrade Id="$upgrade">
      <UpgradeVersion Minimum="$Version" Maximum="$Version" IncludeMinimum="yes" IncludeMaximum="yes"
                      OnlyDetect="yes" Property="SPECULA_SAME_VERSION" />
    </Upgrade>
    <Media Id="1" Cabinet="specula.cab" EmbedCab="yes" CompressionLevel="medium" />
    <Icon Id="Specula.ico" SourceFile="$iconPath" />
    <Property Id="ARPPRODUCTICON" Value="Specula.ico" />
    <Property Id="ARPNOMODIFY" Value="1" />
    <Property Id="ARPNOREPAIR" Value="1" />
    <Property Id="REBOOT" Value="ReallySuppress" />
    <Property Id="MSIRESTARTMANAGERCONTROL" Value="DisableShutdown" />
    <Property Id="MSIDISABLERMRESTART" Value="1" />
    <Property Id="SPECULA_BOOTSTRAP" Secure="yes" />
    <Property Id="SPECULA_WINDOWS_BUILD">
      <RegistrySearch Id="CurrentBuild" Root="HKLM" Key="SOFTWARE\Microsoft\Windows NT\CurrentVersion"
                      Name="CurrentBuildNumber" Type="raw" Bitness="always64" />
    </Property>
    <Property Id="SPECULA_NATIVE_ARCH">
      <RegistrySearch Id="HostCpu" Root="HKLM" Key="SYSTEM\CurrentControlSet\Control\Session Manager\Environment"
                      Name="PROCESSOR_ARCHITECTURE" Type="raw" Bitness="always64" />
    </Property>
    <Launch Condition="NOT ALLUSERS AND NOT DISABLEROLLBACK AND NOT RollbackDisabled" Message="Per-user Windows Installer rollback is required." />
    <Launch Condition="Installed OR (VersionNT64 AND MsiNTProductType = 1 AND SPECULA_NATIVE_ARCH = &quot;AMD64&quot; AND SPECULA_WINDOWS_BUILD &gt;= 22000)"
            Message="This preview requires Windows 11 x64." />
    <Launch Condition="Installed OR (SPECULA_BOOTSTRAP = &quot;1&quot; AND NOT SPECULA_SAME_VERSION)"
            Message="Use SPECULA-Partner-Setup-$Version.exe to install or repair SPECULA." />
    <!-- A public property is a routing check, not publisher authentication. Check REMOVE
         after InstallValidate so that uninstall via Settings and major upgrades still work. -->
    <CustomAction Id="BlockDirectRepair" Error="Use SPECULA-Partner-Setup-$Version.exe for maintenance." />
    <InstallExecuteSequence>
      <Custom Action="BlockDirectRepair" After="InstallValidate"
              Condition="Installed AND NOT UPGRADINGPRODUCTCODE AND NOT (REMOVE = &quot;ALL&quot;) AND NOT (SPECULA_BOOTSTRAP = &quot;1&quot; AND REINSTALL = &quot;ALL&quot;)" />
    </InstallExecuteSequence>
    <StandardDirectory Id="LocalAppDataFolder">
      <Directory Id="userPrograms" Name="Programs">
        <Directory Id="speculaHome" Name="Specula-Partner" />
      </Directory>
    </StandardDirectory>
    <StandardDirectory Id="ProgramMenuFolder" />
    <StandardDirectory Id="DesktopFolder" />
    $rows
    <Component Id="SpeculaRegistration" Directory="speculaHome" Guid="{B77178A4-8FAE-5F88-A796-51A0AE731E20}">
      <RegistryKey Root="HKCU" Key="Software\Specula-Partner\Setup">
        <RegistryValue Name="ProductCode" Type="string" Value="$ProductCode" KeyPath="yes" />
        <RegistryValue Name="Version" Type="string" Value="$Version" />
        <RegistryValue Name="ManifestHash" Type="string" Value="$manifestHash" />
      </RegistryKey>
      <Shortcut Directory="ProgramMenuFolder" Id="SpeculaStart" Name="SPECULA Partner"
                Target="[#$targetId]" WorkingDirectory="$targetDirectory" Icon="Specula.ico" Advertise="no" />
      <Shortcut Directory="DesktopFolder" Id="SpeculaDesktop" Name="SPECULA Partner"
                Target="[#$targetId]" WorkingDirectory="$targetDirectory" Icon="Specula.ico" Advertise="no" />
      <RemoveFolder Id="RemoveHome" Directory="speculaHome" On="uninstall" />
      $remove
    </Component>
    <Feature Id="Application" Title="SPECULA" Level="1" AllowAbsent="no">
      <ComponentRef Id="SpeculaRegistration" />
      $components
    </Feature>
  </Package>
</Wix>
"@
$work = Join-Path ([IO.Path]::GetDirectoryName($Output)) ('wix-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
[IO.File]::WriteAllText("$work\Package.wxs",$source,[Text.UTF8Encoding]::new($false))
& $Wix build "$work\Package.wxs" -arch x64 -bindpath "Payload=$Payload" -intermediatefolder "$work\obj" -pdbtype none -out "$work\Package.msi"
if ($LASTEXITCODE -ne 0) { throw 'WiX package build failed.' }
[IO.File]::Move("$work\Package.msi",$Output)
