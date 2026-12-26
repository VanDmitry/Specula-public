# Measurement reference

The local runtime reserves six channel IDs. Availability depends on configuration, consent, bindings and the build. `RuntimePaths.CreateProbes` always reserves their positions and represents missing configuration as unavailable.

| Channel | Meaning | Availability |
| --- | --- | --- |
| `windows` | Local Windows network evidence | Available in the local runtime. |
| `direct` | HTTPS observation tied to a physical route | Requires a validated HTTPS target, address, interface and source address. |
| `working` | HTTPS observation through the working path | Requires an independently configured target. |
| `server` | SSH or restricted server observation | Requires a configured and trusted endpoint and applicable permissions. |
| `awg-new` | Fresh AWG attempt | Unconfigured in the default Core probe list. The CLI can supply an AWG session with a valid local binding and restricted SSH metrics. |
| `xray-new` | Fresh Xray attempt | Requires a valid local binding and supported session path. |

Windows records interface counts, types, available IP information, traffic counters and errors. Optional DNS observation can record returned addresses. Keep these records private. Compare byte counters only for the same interface over a known interval.

A default settings object configures only the local Windows probe. Legacy `amneziaWg` and `xray` configuration objects are rejected by the current local validation path. Presence of a session implementation does not prove an external VPN is configured.

The stored probe states are `healthy`, `failed`, `unavailable` and `skipped`. The presentation can also show no data, stale data and anomalies. Read timestamps, configuration, completion time and evidence together. A skipped or unavailable test is not a failure. A successful old result does not prove current connectivity. Timeouts, local policy denials and remote failures are different kinds of evidence and do not by themselves establish root cause.

See `src/Specula.Core/Observation.cs`, `Runtime/RuntimePaths.cs`, `src/Specula.Cli/RestrictedMetrics.cs`, `HttpsProbe.cs`, `NetworkProbes.cs` and `src/Specula.Pilot/Telemetry.cs`.
