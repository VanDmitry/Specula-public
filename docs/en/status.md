# Status and limitations

## Checked for the source release

The public source release was built on Windows x64 with .NET SDK 10.0.404. Reported checks include 197 Core tests, 323 receiver tests, 330 Iris checks and four Go tests. A synthetic stand opened the interface twice, recorded samples with a continuous collector session, and stopped with leases released. These checks do not prove every deployment.

## Partial or conditional

HTTPS, SSH and fresh connection paths depend on targets, local permissions, trust material and validated bindings. The LAN receiver, queues, receipts, recovery and signed update paths have targeted local or synthetic tests. The public release does not establish a complete independently reproducible LAN installation, public relay deployment, automatic participant onboarding or end-to-end automatic update.

## In development

Signed package validation and release-feed code are experimental building blocks. Independent provisioning and an end-to-end update with recovery remain unverified. There is no supported automatic update channel.

## Known limits

- There is no ready-made installer in the release. Initium installer artwork is not included.
- The application UI is currently Russian.
- Three optional U07 Python laboratory scenarios were skipped during the release check. They cover encrypted SSH evidence independent of the event stream, lifecycle pressure and clock behavior, and independent process loss with durable evidence.
- Journal age settings are validated but automatic cleanup by age is not enforced. Check available disk space.
- Public relay origins are reserved `.invalid` placeholders.
- Default local settings expose only the Windows observation channel. Legacy configured AWG/Xray targets are rejected by the local validation path.
- Full WPF checks and the synthetic stand require an interactive Windows desktop. The stand's test windows are off-screen.
- A clean VM and independent distributed deployment have not been established by the documented release checks.

## Research directions

Ideas such as a broader distributed observation network and improved evidence analysis are directions for development, without a promised timetable.
