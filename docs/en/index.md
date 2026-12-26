# SPECULA documentation

SPECULA is a Windows network-observation research project. It records timed measurements and presents history so that an operator can compare evidence when an existing connection works while new connections behave differently. A recorded failure is an observation, not an automatic diagnosis.

## A question to investigate

Suppose a call over an existing tunnel keeps going while a second connection stalls. A support engineer wants to know whether the Windows interface also changed. A developer wants to see whether two different checks actually completed in the same interval. Both can begin with a timeline.

An **observer** is one computer recording measurements. A **channel** names the check. A **round** groups observations, and a **journal** preserves them. Compare the last complete round before the symptom with the next one. If Windows stayed up and the working path responded, look for a separate fresh-connection result. An empty slot leaves that question open. The default configuration records Windows evidence only.

## Choose a guide

Start with [Quick start](quick-start.md), explore the [architecture](architecture.md), then read [measurements](measurements.md), [configuration](configuration.md), and [limitations](status.md).

- [Use cases and deployment](deployment.md)
- [Build and test](build.md)
- [User guide](user-guide.md)
- [Operator guide](operations.md)
- [Data and protocols](protocols.md)
- [Dependencies and notices](../DEPENDENCIES.md)
- [Developer guide](developer.md)
- [Troubleshooting](troubleshooting.md)
- [Contributing](../../CONTRIBUTING.md)

Version 0.1.42 is an engineering source release. The application UI itself currently contains Russian text. A ready-made installer is not included.
