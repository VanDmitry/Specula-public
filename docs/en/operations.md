# Operator guide and data

## Operating boundary

The only receiver listener entry point in this source takes a site configuration and binds a private LAN address. The site validates an allowlist and a certificate fingerprint. The server certificate must be in the current user's certificate store with a private key. Never reuse an operating site's trust material for a lab. The public release does not provide a verified complete independent onboarding and delivery procedure. See [Deployment status](deployment.md).

`Specula.Cli runtime status` reads local mode, consent, activity and collector checkpoint. `runtime contact` and `runtime queue` require a participating node and active consent. Queue status is a local observation, not proof that a receiver accepted a particular archive. Do not publish command output containing identities, addresses or tokens.

## Local records and transfer

The collector writes newline-delimited JSON journal segments. An observation contains schema, observation ID, round ID, timestamp, kind, source, probe version, profile, state and code. Optional fields include duration, metrics, evidence and completion time. UTC timestamps and unique IDs matter when comparing rounds. Checkpoint envelopes include a schema and SHA-256 over their serialized value. A malformed record or missing evidence must remain distinguishable from a healthy result.

Closed segments can be compressed and staged in an outbox scoped to a node and its consent time. The outbox records hashes and receipt files; verification rejects conflicting content. The receiver keeps per-node compressed parts and separate metadata. The Field archive validator caps an uncompressed part at 4 MiB and accepts a restricted set of metric and evidence fields. Lines are not split across parts.

The receiver's `Program.cs` registers heartbeat and archive routes under `/v1/{node}/beat` and `/v1/{node}/archive/{part}`, with separate centre routes for viewing, reads and configuration. Authorization, request validation, content hashes and participation gates are part of the implementation. These paths are protocol references for developers, not commands for deploying a public endpoint or proof of successful end-to-end delivery. Inspect `Journal.cs`, `Delivery/Outbox.cs`, `Delivery/FieldArchive.cs`, `Delivery/Exchange.cs` and `receiver/Specula.Receiver/Program.cs` for current validation rules.

See [Data and protocols](protocols.md) for field names, routes and the exact receipt check.

## Review a node

1. Confirm which isolated profile you are inspecting before running any CLI command. Use `runtime status` to distinguish a paused participant from a missing checkpoint.
2. On a participating node compare `runtime contact` with `runtime queue`. The latter returns exit code 3 when items are held for inspection. Do not remove pending files or invent a receipt to clear the queue.
3. At the centre, compare the node identity, last contact and archive inventory under the authorized operator role. The list of contacts alone cannot prove a particular archive arrived. Check the matching receipt. If trust, consent or hashes disagree, stop the test and preserve the isolated evidence for investigation.

## Backup and recovery

Monitor disk space on both ends. Journal maintenance verifies gzip data before removing the corresponding plain segment. The age settings do not enforce automatic purging in this version. Include both loose and compressed records when planning storage.

Treat configuration, node identity, keys and observations as sensitive. Back up only with the participant's authorization and keep copies encrypted and access-controlled. Preserve the association between identity, consent and state; restoring individual files into an active profile can make the record inconsistent. The repository has local checkpoint recovery and queue integrity checks, but no independently validated general disaster-recovery playbook for this release. Test a restore in a disposable environment before relying on it.
