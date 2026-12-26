# Build and test

The 0.1.42 source release requires Windows 11 x64, build 22000 or newer, an interactive desktop, PowerShell 7.5 or later, and .NET SDK 10.0.404. Git is useful for collaboration. Go 1.27.5 x64 is needed for the AWG helper, and WiX CLI 4.0.6 is needed only for the installer engineering build.

Use a separate VM or Windows account with a new profile and no working VPN profiles, certificates, journals or scheduled tasks. Restore dependencies while network access is available, then disconnect external access for isolated tests. Leave loopback available for local socket tests.

## Graphics

The source archive and Git tree include 185 Pilot files and four Iris icons. From the project root, check their paths and SHA-256 values.

```powershell
./setup/Import-Resources.ps1 -DesktopOnly
```

The check reports 189 verified resources. Desktop embeds the four Iris icons. The interface also needs the Art, Gauge and PrecisionAssets directories from assets/Pilot next to the executable. The `scripts/publish.ps1` script copies them into its local package. [Asset and mark terms](../ASSETS-LICENSE.md) apply.

## Prepare dependencies

Install [Git](https://git-scm.com/download/win), [PowerShell](https://github.com/PowerShell/PowerShell/releases), [.NET](https://dotnet.microsoft.com/download/dotnet/10.0) and, for AWG work, [Go](https://go.dev/dl/). Open a new PowerShell session in the project root. A source ZIP is sufficient to build the application. The engineering installer script needs a clean Git commit and separately authorized Initium resources.

```powershell
dotnet --version
go version
dotnet restore Specula.slnx --locked-mode
dotnet restore tests/Specula.Receiver.Tests
dotnet restore tests/Iris.Tests
dotnet restore tools/Specula.C4
dotnet restore src/Specula.Physical -r win-x64 --locked-mode
foreach ($project in 'Desktop','Cli') {
    dotnet restore "src/Specula.$project" -r win-x64 --locked-mode
}
Push-Location tools/awg-control
go mod download
go mod verify
Pop-Location
```

Go checks dependencies against go.sum. The installer build checks pinned SHA-256 values for WiX, the helper and artwork. Investigate a mismatch before proceeding. Choose a fresh output directory for each build.

## Build and tests

```powershell
dotnet build Specula.slnx -c Debug --no-restore -m:1 --disable-build-servers
dotnet test tests/Specula.Tests -c Debug --no-build
dotnet test tests/Specula.Receiver.Tests -c Debug --no-restore
dotnet run --project tests/Iris.Tests --no-restore -- "$PWD/../iris"
dotnet build tools/Specula.C4 --no-restore
./tools/Specula.C4/review.ps1 -Executable ./tools/Specula.C4/bin/Debug/net10.0/Specula.C4.exe -Destination ../demo
Push-Location tools/awg-control
go test ./...
Pop-Location
```

Receiver tests use local sockets. Three optional U07 SSH scenarios were not verified in the release check. They require Windows, a separate Python environment with the pinned packages in `tools/c6/u07/requirements.txt`, and `SPECULA_U07_LAB=1`. They are skipped by default. Iris tests need a normal Windows account with access to local named events. A restricted sandbox can deny mutexes or TCP listener inspection.

## Review and pilot runtime

The default desktop build, including the output of `scripts/publish.ps1`, runs as a review-only preview. It does not activate the participation-based collector. The script creates a local framework-dependent package under `artifacts/partner-review-win-x64`, with Pilot graphics, documentation and license notices.

```powershell
./scripts/publish.ps1
```

For a consent-based pilot runtime, publish Desktop with `PilotRuntime=true` and keep Desktop and CLI in sibling directories. Use a disposable environment. This runtime can initialize state, start a background watcher and attempt to register a Windows logon task on first consent outside an isolated profile. The UI currently uses Russian labels.

```powershell
$out = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet publish src/Specula.Desktop -c Release -r win-x64 --self-contained false -p:PilotRuntime=true -o "$out/Desktop"
dotnet publish src/Specula.Cli -c Release -r win-x64 --self-contained false -o "$out/CLI"
Copy-Item ./assets/Pilot/* "$out/Desktop" -Recurse
$env:SPECULA_D01_HOME = "$out/State"
& "$out/Desktop/Specula.exe"
```

Keep `SPECULA_D01_HOME` set and run CLI commands from the same PowerShell session. This selects the disposable profile and disables the Windows logon adapter. Closing the window can leave collection active. Use the tray action to stop observation and exit, or run `& "$out/CLI/Specula.Cli.exe" runtime exit` from the same profile and wait for confirmation. Disable logon startup in the application settings when appropriate.

## Isolated synthetic run

From a fresh source copy without bin or obj folders, use a new PowerShell session. These commands create a temporary copy and substitute the in-memory no-network sample. The Debug stand has no Windows logon adapter. The test opens two off-screen windows, verifies continuity, stops collection and checks lease release.

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$stand = "$work/stand"
New-Item -ItemType Directory -Path $work | Out-Null
Copy-Item -LiteralPath ./src,./tests,./setup,./assets,./global.json,./Directory.Build.props -Destination $work -Recurse
& "$work/setup/Import-Resources.ps1" -DesktopOnly
Copy-Item "$work/tests/Headless/RuntimePaths.fixture" "$work/src/Specula.Core/Runtime/RuntimePaths.cs" -Force
dotnet publish "$work/src/Specula.Cli" -c Debug -r win-x64 --self-contained false -o "$stand/CLI"
dotnet publish "$work/tests/Specula.Pilot.Tests" -c Debug -r win-x64 --self-contained false -p:PilotRuntime=true -o "$stand/Desktop"
Copy-Item "$work/assets/Pilot/*" "$stand/Desktop" -Recurse
& "$work/tests/Headless/Test-Headless.ps1" -Stand $stand
```

Expect PASS messages for continuity and explicit stop. To inspect the synthetic journal in a visible Debug preview, build the Debug solution and use a separate empty profile.

```powershell
dotnet build Specula.slnx -c Debug
$env:SPECULA_D01_HOME = "$work/preview"
$desktop = "$PWD/src/Specula.Desktop/bin/Debug/net10.0-windows10.0.19041.0"
Copy-Item ./assets/Pilot/* $desktop -Recurse -Force
& "$desktop/Specula.exe" --history-only --data "$stand/State/journal"
```

The preview opens the supplied journal in review mode. Close its window after inspection and exit the dedicated PowerShell session to clear the stand variables. Never package the build containing RuntimePaths.fixture as the normal application.

For the WPF harness, copy assets/Pilot to `tests/Specula.Pilot.Tests/bin/Debug/net10.0-windows10.0.19041.0`. Run `Specula.Pilot.Tests.exe` with `--consent`, `--indicator` and a new report path, `--parameters` and a new directory, or `--data` and an absolute path to a synthetic journal. The full review needs a journal with populated channels and creates `results/fixture`. For another run, move the results directory and supply the saved fixture path. Keep generated screenshots and journals out of Git.

## Installer engineering build

The source release has no installer or Initium artwork. This build requires 40 additional Initium resources and separate rights to use them. With authorization and the full resource archive, import them with `./setup/Import-Resources.ps1 -Archive ../SPECULA-0.1.42-resources.zip`. Pilot and Iris are verified against the inventory. Create a local Git commit first if working from a ZIP.

```powershell
dotnet tool install wix --version 4.0.6 --tool-path "$PWD/../wix"
dotnet restore setup/Shell/Setup.csproj -r win-x64 --locked-mode
dotnet restore setup/Tests/Tests.csproj -p:InitiumArt="$PWD/assets/Initium"
./setup/Prepare-Art.ps1 -VerifyOnly -Out ./assets/Initium
./setup/Build.ps1 -Out "$PWD/../package" -Wix "$PWD/../wix/wix.exe" -Offline
Get-FileHash ../package/delivery/*.exe -Algorithm SHA256
```

The script builds code and Iris from HEAD with verified Pilot and Initium resources, runs shell tests, verifies the MSI and writes build.json. The delivery directory also contains license and third-party notices. The resulting EXE is an engineering build. Test installation only on a fresh VM with an ordinary local account and no previous SPECULA installation. Check its hash against build.json, review the consent dialog, and use the explicit stop action before leaving the VM.
