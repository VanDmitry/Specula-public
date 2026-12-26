# Data and protocols

Use this reference to follow one synthetic observation through the code. Live journals can identify participants and reveal network details. Do not attach them to a public issue.

## From a round to a file

A round groups related observations by `round`. Each row has its own `id`. The collector writes one JSON object per line. `Journal.cs` recognizes `specula-YYYY-MM-DD.jsonl`, an optional six-digit segment suffix before the extension and the compressed `.jsonl.gz` form.

| Fields | Interpretation |
| --- | --- |
| `schema`, `id`, `round` | Format version, record identity and round identity |
| `at`, `completedAt` | Observation time and optional completion time. The model uses completion time when available to decide when the result was known. |
| `kind`, `source`, `version`, `appVersion` | Record type, channel, probe version and application version |
| `profile` | Network and server labels plus a fingerprint of the measurement configuration |
| `state`, `code` | Result category and more specific reason |
| `durationMs`, `metrics`, `evidence` | Optional timing, numeric values and contextual strings. Missing values carry no numeric meaning. |

The fixture supplies `synthetic_sample` for `windows`. Its process identifier helps the test detect a restart. It has no measured network latency. A local checkpoint tracks collector progress separately from the sample history. A checkpoint cannot establish remote delivery.

## What the optional outbox acknowledges

```text
closed local archive
    | validate rows and consent window
    v
compressed part + SHA-256  ... HTTPS ...>  receiver storage
    |                                      |
    +<... receipt for node, part, digest ..+
    |
persist .ack and remove redundant outbox .gz
```

This is a conditional protocol path. The local demo never sends an archive.

1. `Delivery/Outbox.cs` groups work by node and enrollment time. Staging excludes records before consent, checks each line and splits only between records. A bad segment can block its own transfer.
2. `FieldArchive.cs` limits a part to 4 MiB uncompressed and 4 MiB plus 65,536 bytes on the wire. The digest covers compressed bytes. A `.sha256` file seals the part. A `.staged` marker records the source fingerprint.
3. Before deleting the redundant pending copy, the sender checks the local bytes and matches the receipt's node, part identifier and SHA-256. It saves the receipt as `.ack`. Acknowledgment leaves the original journal archive in place. The maintenance routine compresses eligible segments but does not enforce age-based deletion in this release.

## Receiver surfaces

These are route patterns from `receiver/Specula.Receiver/Program.cs`. They are for code review and isolated tests. No public service or credentials are provided.

| Method and route | Purpose |
| --- | --- |
| `POST /v1/{node}/beat` | Exchange node status and control information |
| `PUT /v1/{node}/archive/{part}` | Submit a compressed part for validation and storage |
| `GET /v1/centre` and `GET /v1/centre/policy-faults` | Inspect centre state or policy problems |
| `POST /v1/centre/{node}/read` | Record a read operation or request an archive |
| `PUT /v1/centre/{node}/config` | Submit a node configuration change |
| `GET /v1/centre/{node}/archives` and `GET /v1/centre/{node}/archives/{part}` | List stored parts or read a particular part |

Node routes use GUIDs. The LAN listener checks client addresses and uses HTTPS. Endpoint authorization is separate from network access. The store separates `Data/Observations` from `Data/Metadata`. For diagnostic boundaries, read the [operator guide](operations.md) and [LAN prerequisites](deployment.md).
