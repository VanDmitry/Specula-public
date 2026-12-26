# Architecture

In a participating build, Desktop is the Windows Presentation Foundation (WPF) interface. Another Desktop process runs with `--watch` and supervises the command-line (CLI) collector. The collector uses the Core library. Desktop renders state and history. Core validates settings, runs configured probes, writes local observations and manages durable state. The optional Physical helper and AWG helper serve narrower measurement paths. The receiver is a separate ASP.NET Core process.

```text
Desktop and tray  →  Watcher   →  CLI collector  →  Core probes
       ↑                                                ↓
       └──────────────── Local journal ←────────────────┘

Closed segments ···→ Local outbox ···→ Separate receiver
```

Arrows describe the local runtime and local data. Dots represent the conditional delivery path, subject to participation and configuration. This path does not establish a turnkey public network deployment.

A node has an identity, consent decision and runtime state. A measurement round creates observations with time, source, state and evidence. The collector writes newline-delimited JSON and checkpoints. Desktop reads local state rather than treating a UI action as proof that a probe succeeded. Closed journal segments can be staged in a consent-scoped outbox; hashes and receipts support integrity checks. Receiver storage and status handling are separate from the desktop.

## Trust boundaries

A local participant grants collection and participation separately. Network targets require configuration and validation. The LAN receiver validates private addresses and client allowlists and loads a certificate with a private key from the current user's certificate store. LAN clients use certificate validation with support for a local pin. Credentials and private keys belong in a protected environment, never examples or source control. Internet relay origins in the public source use reserved invalid domains.

LAN delivery, signed updates and relay code have laboratory coverage. They are not evidence of an independently reproducible end-to-end public service. See [Deployment status](deployment.md) and [Data and operations](operations.md).

Key implementation references are `src/Specula.Core/Runtime`, `src/Specula.Core/Delivery`, `src/Specula.Desktop`, `src/Specula.Cli`, `src/Specula.Pilot` and `receiver/Specula.Receiver`.
