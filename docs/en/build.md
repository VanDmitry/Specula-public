# Build, run and test

The 0.1.42 source release targets Windows 11 x64, build 22000 or newer. Use PowerShell 7.5+, .NET SDK 10.0.404, Git for collaboration and an interactive Windows desktop. Go 1.27.5 is used for the AWG helper. No finished installer is supplied. The installer sources also need separate Initium artwork, WiX 4.0.6 and rights to that artwork.

Install [PowerShell](https://github.com/PowerShell/PowerShell/releases) and the [x64 .NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0). [Git](https://git-scm.com/download/win) is optional for a source ZIP. [Go](https://go.dev/dl/) is optional for the main solution. Use a fresh checkout for the [synthetic demo](quick-start.md) before generating any build outputs.

From the repository root in PowerShell, verify assets and restore the projects. The first restore needs access to NuGet or a populated offline feed. The resource check must report 189 verified files. Desktop embeds the four Iris icons. Copy all three Pilot directories beside the executable for manual launches.

```powershell
./setup/Import-Resources.ps1 -DesktopOnly
dotnet --version
dotnet restore Specula.slnx --locked-mode
dotnet restore tests/Specula.Receiver.Tests
dotnet restore tests/Iris.Tests
dotnet restore tools/Specula.C4
dotnet build Specula.slnx -c Debug --no-restore -m:1 --disable-build-servers
dotnet test tests/Specula.Tests -c Debug --no-build
dotnet test tests/Specula.Receiver.Tests -c Debug --no-restore
dotnet run --project tests/Iris.Tests --no-restore -- "$PWD/../iris-fixture"
```

The receiver tests use local sockets. Three optional U07 SSH scenarios were not run in the release check. They require a separate Python environment and `SPECULA_U07_LAB=1`; do not enable them on a production host. Windows named objects and local TCP inspection can be denied by restricted sandboxes.

## Preview and normal runtime

`scripts/publish.ps1` publishes a Release Desktop and CLI layout, copies Pilot graphics, documentation and licenses, and creates a local archive under `artifacts`. With its default properties the desktop is a review-only preview. It restores dependencies using a separate `.tooling` cache and requires the SDK. To inspect its empty preview, run `& "./artifacts/partner-review-win-x64/Desktop/Specula.exe" --history-only` and close the window when done.

```powershell
./scripts/publish.ps1
```

The consent-based pilot runtime requires a separate build with `PilotRuntime=true`. The two output directories must be siblings. The commands below use the framework-dependent runtime installed with the SDK.

```powershell
$out = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet publish src/Specula.Desktop -c Release -r win-x64 --self-contained false -p:PilotRuntime=true -o "$out/Desktop"
dotnet publish src/Specula.Cli -c Release -r win-x64 --self-contained false -o "$out/CLI"
Copy-Item ./assets/Pilot/* "$out/Desktop" -Recurse
$env:SPECULA_D01_HOME = "$out/State"
& "$out/Desktop/Specula.exe"
```

Run this pilot build only in a dedicated environment. On first participation, the application asks for consent and initializes a local profile. It can start a background watcher and attempt to register a Windows logon task on first consent outside an isolated profile. The UI is currently Russian. Keep `SPECULA_D01_HOME` set and run CLI commands from the same PowerShell session. This selects the disposable profile and disables the Windows logon adapter. Closing the window can leave observation running; use the tray action to stop observation and exit, or use `& "$out/CLI/Specula.Cli.exe" runtime exit` and wait for confirmation. `runtime pause`, `resume`, `stop`, and `status` operate on the selected local profile. See [User guide](user-guide.md).

The separate [synthetic quick start](quick-start.md) uses a modified disposable fixture. Never ship that test build as normal software.
