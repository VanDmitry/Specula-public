# SPECULA · Windows network observatory

A VPN session can keep working while new connections time out. SPECULA records what each configured check saw, when it ran and which results were missing. Use the Precision desktop interface to compare events over time and decide what to investigate next. A single failure cannot identify the cause.

**0.1.42 is an experimental source release.** The application interface is in Russian. The guides are in English. There is no ready-made installer.

[Try the synthetic demo](docs/en/quick-start.md) · [Browse the guides](docs/en/index.md) · [Inspect the architecture](docs/en/architecture.md) · [Contribute](CONTRIBUTING.md)

![Precision showing a synthetic working-path series in the Russian-language Windows interface](site/assets/precision-synthetic.png)

*Public 0.1.42 interface with generated observations. The quick start uses a smaller Windows-only fixture.*

## Get the source

Use [Release v0.1.42](https://github.com/VanDmitry/Specula-public/releases/tag/v0.1.42) for the application snapshot. These guides were added after the release. Keep them open while working with the tag.

```powershell
git clone --branch v0.1.42 --single-branch https://github.com/VanDmitry/Specula-public.git
Set-Location Specula-public
./setup/Import-Resources.ps1 -DesktopOnly
```

On Windows 11 x64 (build 22000+), use PowerShell 7.5+ and .NET SDK 10.0.404. Expect 189 verified resources. Follow [Build and run](docs/en/build.md) for tool downloads, ordinary builds and tests. A default desktop build opens in review mode. Collection requires a separate pilot build and consent. The [synthetic walkthrough](docs/en/quick-start.md) needs no VPN or remote target.

## What you can investigate

- **One computer.** The local observer records Windows interface evidence. The journal and charts preserve history across rounds. HTTPS and SSH checks require authorized targets. A configured HTTPS request does not open a fresh VPN.
- **A receiver on a LAN.** The receiver, closed-segment queue and receipts have targeted tests. [Deployment](docs/en/deployment.md) explains the missing end-to-end verification.
- **Beyond the LAN.** Public relay origins are `.invalid` placeholders. Automatic external enrollment and updates are not supported deployment paths. Three Python U07 laboratory cases remain unchecked. See [status and limitations](docs/en/status.md).

Use a dedicated profile with no working credentials or journals. Start with `config/settings.local.example.json`. The other configuration examples are illustrative. Scripts that change routes, install services or contact targets belong in authorized labs only. Report sanitized problems through [GitHub Issues](https://github.com/VanDmitry/Specula-public/issues).

## Find your way around

| Area | Contents |
| --- | --- |
| `src` | Core, CLI, Desktop, Pilot and the separate Physical helper |
| `receiver` | LAN receiver and operator tools |
| `assets/Pilot` and `src/Specula.Desktop/Iris` | 185 Pilot resources and four embedded icons |
| `tests`, `tools`, `lab` | Test harnesses, utilities and experiments |
| `setup` and `scripts` | Resource checks, packaging sources and build scripts. Initium installer artwork is excluded. |
| `site` and `docs/en` | [Static site build and preview](tools/pages/README.md) and English guides |

## Copyright and distribution

Copyright © 2026 Dmitry Vaneev. The copyright holder confirmed authority to license all included code contributions, including C4.

SPECULA's own source code, including the application, receiver, CLI, tests, research utilities, site code and build scripts, is licensed under [GNU AGPL version 3 only](LICENSE) (AGPL-3.0-only). Preserve notices and supply corresponding source when distributing covered software. Section 13 describes the source offer for users interacting remotely with a modified version over a network.

[Separate terms](ASSETS-LICENSE.md) cover the name, logo, Pilot and Iris artwork, including artwork visible in the screenshots. Preserve those terms. Third-party components retain their own [licenses and notices](third-party/SOURCES.md). See the [dependency inventory](docs/DEPENDENCIES.md) and [extended build notes](docs/BUILD.md).
