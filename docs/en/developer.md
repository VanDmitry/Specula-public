# Developer guide

Start from [Build and test](build.md). Clone the public repository, create a branch, and make changes against the published source. The build pins the SDK in `global.json`. Lock files and Go checksums pin dependency versions.

| Area | Entry points |
| --- | --- |
| Local collection and persistence | `src/Specula.Core/Collector.cs`, `Journal.cs`, `Runtime` |
| Consent and local control | `src/Specula.Core/Runtime`, `src/Specula.Cli/RuntimeCommands.cs` |
| Desktop and visualization | `src/Specula.Desktop/App.xaml.cs`, `MainWindow.xaml.cs`, `src/Specula.Pilot` |
| Receiver | `receiver/Specula.Receiver/Program.cs`, including its `Endpoint` class |
| Transport and queues | `src/Specula.Core/Delivery` |
| Synthetic stand | `tests/Headless/RuntimePaths.fixture`, `Test-Headless.ps1` |
| Tests | `tests/Specula.Tests`, `tests/Specula.Receiver.Tests`, `tests/Iris.Tests`, `tests/Specula.Pilot.Tests` |

## Make a small test change

Use a fresh clone and create a branch using the [contribution guide](../../CONTRIBUTING.md). After restoring the solution, open `tests/Specula.Tests/C1RuntimeTests.cs`. In `HangRequiresConfirmationAndResumeRestartsGrace`, immediately after the assertion for `Health.Current` at `now`, add this check for one second later.

```csharp
Assert.Equal(Health.Current, health.Evaluate(now.AddSeconds(1)));
```

```powershell
dotnet test tests/Specula.Tests -c Debug --no-restore --filter FullyQualifiedName~C1RuntimeTests
git diff -- tests/Specula.Tests/C1RuntimeTests.cs
```

Expect eight tests to pass on 0.1.42. Remove the trial line before preparing a real change. Run the full affected suites and summarize the results in your pull request.

## Trace the preview

Open `Specula.slnx` in a .NET 10 capable debugger. Build the default Debug configuration. After the [synthetic walkthrough](quick-start.md), use the same Desktop output folder with the copied art. Set the launch arguments to `--history-only --data "<absolute path to the synthetic journal>"`. Break in `App.OnStartup` in `src/Specula.Desktop/App.xaml.cs`, verify `ReviewOnly`, then follow `OpenReview` into `MainWindow`. The preview should construct the Precision panel without starting a watcher.

For a collector change, follow `src/Specula.Cli/Program.cs` to `RuntimeCommands.RunAsync` and `Collector.cs`. Test it using the disposable stand, keeping live targets out of the profile.

## Artwork and tests

The 189 Pilot and Iris resources are included. `setup/Import-Resources.ps1 -DesktopOnly` verifies their pinned hashes. Changes to graphics may require corresponding updates to inventories, source pins and visual tests. Follow [asset and mark terms](../../ASSETS-LICENSE.md), preserve third-party notices and do not commit generated outputs, live profiles or personal observations.

The test fixture changes the probe implementation in a disposable copy. It is for isolation and must not be merged into or shipped as the normal runtime.
