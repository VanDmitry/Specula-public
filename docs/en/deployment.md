# Use cases and deployment status

| Scenario | Status in 0.1.42 | What is established |
| --- | --- | --- |
| One Windows computer | Local runtime and synthetic stand checked | A local observer can record a Windows channel, keep history and display state. Additional channels require independent configuration and consent. |
| Observer and LAN centre | Partial, constrained checks | Receiver and delivery paths have local and synthetic tests. A complete independent deployment procedure has not been validated for this public source release. |
| Multiple remote observers over the Internet | Research direction | Relay and enrollment components exist, but the public build has invalid placeholder origins and no verified turnkey external onboarding. |
| Automatic update | Experimental | Verification and delivery components exist. Independent end-to-end update deployment is not confirmed. |

## Local path

Use the [synthetic quick start](quick-start.md) first. For live local operation, use a dedicated Windows profile and follow the consent and stop instructions in [Build and run](build.md). A healthy Windows channel does not prove that a VPN or remote service is healthy.

## LAN laboratory boundary

The receiver's `Site` model requires an existing absolute local root and access directory, a private IPv4 bind address, a port from 1 to 65535, a nonempty private-client allowlist and a SHA-256 certificate fingerprint. The receiver resolves a matching certificate with a private key from the current user's certificate store. The access directory must be outside the data root. The server certificate must match the service address. Without a local pin the LAN path uses ordinary certificate validation. A configured DER pin must match the exact server leaf for the specific address and port. Never install a test leaf as a system trust anchor. Delivery and receipt tests use fixtures and local connections.

These are prerequisites visible in code, not a verified installation recipe. Public documentation currently lacks a validated independent procedure to create the full trust material, enroll a fresh observer, transfer a closed segment, and inspect its receipt end to end. Do not copy real addresses or keys into a test. To complete this scenario, prepare a disposable isolated network and fresh certificates and credentials, document each setup command, verify transfer and acknowledgement, test restart and failure, and review the resulting instructions before declaring support. No active external probes are needed.

## What you can test now

On a disposable Windows machine with loopback available, use [Build and run](build.md) to restore and run `tests/Specula.Receiver.Tests`. Keep `SPECULA_U07_LAB` unset. The checked baseline is 323 passes and three optional skips. Investigate any failures before attempting further work. This suite exercises local components without provisioning a second computer. See [receiver interfaces](protocols.md) and [operator diagnostics](operations.md) for how to interpret the results.

## Future remote topology

```text
Observer A ···→
                 Centre ···→ Comparison and history
Observer B ···→
```

The dotted connections are an architectural direction. They do not imply public relay availability, automatic enrollment or deployment readiness.
