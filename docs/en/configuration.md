# Configuration reference

Settings are JSON and use camelCase. The default local root is `%LOCALAPPDATA%/Specula-Partner`; `SPECULA_D01_HOME` selects an explicit isolated root. The runtime reads `settings.local.json` there and keeps state and journals under the same root. Do not share real profiles, private keys, tokens or local journals.

A safe no-target example is provided in `config/settings.local.example.json`.

```json
{
  "network": "lab",
  "server": "local",
  "configuration": "synthetic",
  "mode": "normal",
  "controlIntervalSeconds": 180
}
```

This example supplies no remote address. Missing optional fields take application defaults. It does not itself generate measurements or grant consent.

| Field | Role and constraints |
| --- | --- |
| `network`, `server`, `configuration` | Local profile labels, each 1–80 characters without control characters. |
| `mode` | Normal, research or incident. DNS observation has additional normal-mode constraints. |
| `controlIntervalSeconds` | 15–86,400. DNS observation requires at least 180 seconds. |
| `freshIntervalSeconds` | 300–86,400. |
| `timeoutSeconds` | 2–60, with stricter minimums for some bindings. |
| `parallelism` | 1–5. |
| `dailyLogBytes` | 10,000–250,000,000 bytes per segment. Several segments can be written in one day. |
| `archiveAfterDays`, `retentionDays` | Validated as at least one day with retention at least as long. In 0.1.42 `Journal.MaintainAsync` ignores both ages. Monitor disk usage and do not rely on automatic deletion. |
| `dnsName` | Optional DNS name. Enabling DNS requires a separate local decision. |
| `direct`, `working` | Optional HTTPS targets. HTTPS URLs cannot contain credentials, query or fragment. Physical direct probes require source address and interface. |
| `ssh` | Optional SSH target with trusted host keys and validated user, port and paths. |
| `awgBinding`, `xrayBinding` | Opaque local bindings with additional validation; they are not ready-to-use example credentials. |

`config/settings.example.json` illustrates the shape of optional targets using documentation addresses and an example domain. It is not a working endpoint and should not be used to probe the Internet. `config/awg.example.json` and `config/xray.example.json` illustrate laboratory agents; the current local path rejects legacy `amneziaWg` and `xray` target objects. The 0.1.42 defaults are 180 seconds between control rounds, 300 seconds for fresh attempts, a 15-second timeout and parallelism of three. The segment limit defaults to 5,000,000 bytes. A mode or target change can affect what consent permits.

## Receiver site fields

The listener takes one absolute path to a site JSON document. The public source contains no usable trust bundle. These fields describe the `Site` record, not a complete configuration.

| Field | Requirement |
| --- | --- |
| `root` | Existing absolute local storage directory |
| `accessDirectory` | Separate existing absolute local directory outside the data root |
| `address` and `port` | Private IPv4 listener, port 1 through 65535 |
| `clients` | Nonempty list of allowed private IPv4 addresses |
| `certificateSha256` | SHA-256 fingerprint of a matching certificate in `CurrentUser/My` with a private key |

See the [deployment boundary](deployment.md) before considering any laboratory setup. See `receiver/Specula.Receiver/Program.cs` for the site checks. The observer uses `src/Specula.Core/Settings.cs` and `Integration/LocalObservation.cs`. The version and scope affect consent. Change configuration only in a dedicated test profile.
