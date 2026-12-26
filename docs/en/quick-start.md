# Try SPECULA with synthetic data

This path builds a disposable Debug test stand. It uses an in-memory synthetic sample and does not configure a network target. The test driver opens two windows off-screen, checks that collection continues between them, then stops the stand. Use an isolated Windows account or VM without production profiles. The stand is for testing and must not be packaged as a release.

## Requirements

Windows 11 x64, PowerShell 7.5 or later, .NET SDK 10.0.404, and an interactive desktop. Download the [source release](https://github.com/VanDmitry/Specula-public/releases/tag/v0.1.42) or clone the repository. Install the SDK from [Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0) and PowerShell from its [official releases](https://github.com/PowerShell/PowerShell/releases). Use a fresh source tree without `bin` or `obj` folders. Extract the ZIP and open its top-level folder containing `Specula.slnx`. Alternatively, with [Git](https://git-scm.com/download/win) installed, use a dedicated PowerShell session and run the following commands.

```powershell
git clone --branch v0.1.42 --single-branch https://github.com/VanDmitry/Specula-public.git
Set-Location Specula-public
```

Git checks out the tag in detached HEAD mode. That is expected. Keep this guide open, since the original tag predates the English documentation.

## 1. Check the source

Open PowerShell at the repository root and verify the included graphics.

```powershell
dotnet --version
./setup/Import-Resources.ps1 -DesktopOnly
```

The version should report 10.0.404 or a compatible patch. The resource check should report 189 verified resources. Stop if a command fails. Use the same shell for every remaining step.

## 2. Build the disposable stand and viewer

Keep NuGet access available for the builds unless you have an offline package cache. The first two publishes use a copy of the source. The last build creates the regular viewer from the unchanged checkout.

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
dotnet build Specula.slnx -c Debug
```

## 3. Record synthetic samples

Expect both publishes and the Debug build to succeed. You can now disconnect the lab from external networks. The fixture replaces network probes, and the script checks for that replacement before starting the collector.

```powershell
& "$work/tests/Headless/Test-Headless.ps1" -Stand $stand
```

Expect two PASS messages for continuity and explicit stop. The test writes only synthetic samples under `$stand/State/journal`. Its windows are deliberately off-screen. It stops collection in a `finally` block and checks that leases are released.

## 4. Open Precision

Copy the graphics to the normal viewer and open the test journal. The absolute journal path is required.

```powershell
$desktop = "$PWD/src/Specula.Desktop/bin/Debug/net10.0-windows10.0.19041.0"
Copy-Item ./assets/Pilot/* $desktop -Recurse -Force
$env:SPECULA_D01_HOME = "$work/preview"
& "$desktop/Specula.exe" --history-only --data "$stand/State/journal"
```

Look for the Russian-language Precision window with synthetic Windows observations. The five other channels have no configured probes. The working-path chart on the project page uses a different, richer test fixture. No network conclusion can be drawn from either display.

## 5. Finish

Close the preview window. The `--history-only` flag keeps this viewer out of the tray. Exit the dedicated shell to clear `SPECULA_HOME` and `SPECULA_D01_HOME` set by the test. Remove the temporary directory only after all test processes have exited. For the normal consent-based runtime and its stopping controls, see [Build and run](build.md).
