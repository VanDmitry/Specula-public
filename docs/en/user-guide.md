# User guide

## Read a round

1. Start with the left column. From top to bottom the six slots are Windows, direct HTTPS, SSH, the working path, fresh AWG and fresh Xray. See the [channel reference](measurements.md).
2. Compare the selected time with the latest completed round. The central chart plots timing by channel. The rows below it indicate which checks returned results at that time.
3. Read the details on the right before interpreting the needle. For example, a 12 ms working-path sample and five empty slots tell you about exactly one check. They say nothing about whether a fresh tunnel would work.
4. Use the journal selector to review earlier records. Check the time and profile before comparing a historical result with a current one.

## Controls and settings

The main instrument presents channels, recent evidence and a history view. Its indicators reflect recorded states and freshness. A gauge can show a measured duration when sufficient evidence exists; a blank or unavailable value means the evidence is absent or not suitable for that display. The history and graph views let you compare recorded events over time. Do not infer a cause solely from a color or a missing value.

The current application UI uses Russian labels. F2 opens the journal picker in review mode and management controls in the pilot runtime. F3 opens observation parameters. In a read-only window, use these controls to inspect the profile. Changes to live channels require a participating runtime. Pause and wait for collection to finish before changing DNS permission. The tray icon summarizes runtime state. A consent dialog appears before local participation. Enabling a probe or a DNS decision is separate from merely viewing history.

## Pause or stop

Pause sets the requested mode immediately. Wait for the collector to release its lock before resuming. Closing the main window can leave the collector running under the watcher. To end collection, use the tray's stop-observation-and-exit action and wait for confirmation. In an isolated package, `CLI/Specula.Cli.exe runtime exit` requests a controlled stop and exit; it reports whether completion was confirmed. `runtime status` reports local mode, consent and checkpoint state. Set `SPECULA_D01_HOME` consistently for commands intended for an isolated profile.

A read-only Debug preview can open a synthetic journal with `--history-only --data` without creating a tray icon as shown in [Quick start](quick-start.md). That preview is distinct from the consent-based runtime.
