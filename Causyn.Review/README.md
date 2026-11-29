# Causyn.Review

`Causyn.Review` validates recorded review artifacts and replays their citations against bytes supplied by the caller. It targets `net10.0`, has no package dependencies, and performs no I/O.

```csharp
using Causyn.Review;

var snapshot = new Dictionary<string, ReadOnlyMemory<byte>>
{
    ["sample"] = "abc"u8.ToArray()
};
ArtifactValidationResult result = ArtifactValidator.Validate(artifactUtf8, snapshot, cancellationToken);
```

The artifact and snapshot buffers and the snapshot dictionary must remain stable until the synchronous call returns. Omit the snapshot for artifact-only checks. Cancellation throws `OperationCanceledException`.

## Schema 1

Supply UTF-8 JSON without a BOM. Field names are case-sensitive; duplicate properties (including escaped spellings of the same name) are rejected throughout. Unrecognized fields are ignored under schema 1. Unknown integer schema versions have no replay semantics. The schema version, profile ID and positive integer profile revision, and package version are independent. The profile identifies the recorded policy; the validator does not look it up.

```json
{
  "schemaVersion": 1,
  "reviewProfile": { "id": "example-review", "revision": 1 },
  "producer": "example-tool",
  "complete": true,
  "requiredPhases": ["inspection"],
  "phases": [{ "id": "inspection", "outcome": "succeeded" }],
  "evidence": [{
    "id": "sample",
    "byteLength": 3,
    "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
  }],
  "findings": [{
    "claim": "The sample starts with a.",
    "citations": [{ "evidenceId": "sample", "start": 0, "end": 1, "excerpt": "a" }]
  }]
}
```

All shown fields except `producer` are required. IDs are opaque, nonempty, ordinal strings; their contents are never resolved as paths or URLs. Evidence IDs and phase IDs must be unique within their respective lists. Repeated citations to the same evidence are allowed. Every citation must reference a manifest entry. SHA-256 is 64 hexadecimal digits (either case) over the exact supplied bytes; the declared byte length must also match. Snapshot entries absent from the manifest are ignored after size checks.

A citation range is nonempty and half-open: `0 <= start < end <= byteLength`. Offsets count bytes from zero. The slice must decode as strict UTF-8 and equal the JSON-decoded excerpt. The validator compares exact bytes against the strict UTF-8 encoding of that excerpt; it never normalizes Unicode, line endings, or a byte order mark within evidence. Without bytes it still checks the declared range and whether the excerpt could fit exactly.

The artifact declares at least one required phase. `complete: true` requires a `succeeded` record for each required phase. Other outcomes are `failed`, `canceled`, and `skipped`. Incomplete artifacts may have missing phase records; even a successful phase list does not require a producer to claim completeness. The validator checks recorded consistency and cannot prove that any phase ran or that the declared phase list matches an external policy.

## Results and limits

- `Valid` means the recorded artifact is consistent and all its citations are `SourceAnchored`. Inspect `RecordedComplete` separately; a consistent incomplete run can be valid. A source anchor does not verify a finding's truth.
- `IncompleteReplay` means the only detected issue was missing citation bytes. Missing bytes are never a digest mismatch. `Invalid` means there is at least one detected consistency or replay error; inspect `Issues` and the individual citation statuses. Indices are zero-based positions in the wire arrays.
- `MalformedArtifact`, `UnsupportedSchemaVersion`, and `LimitExceeded` stop validation. The JSON depth limit is enforced by the parser and reported as malformed JSON. Duplicate manifest IDs reject replay because the references are ambiguous.
- `Provenance` is always `Unauthenticated`, including when the artifact names a producer or every citation anchors.

Limits: 1 MiB of JSON and JSON nesting depth 16; 256 manifest entries, 256 snapshot entries and 256 findings; 64 required phases and 64 phase records; 2,048 citations total; 4 MiB per evidence item and 32 MiB across the supplied snapshot. Citation ranges and excerpts are limited to 16 KiB. IDs and producer strings are limited to 128 UTF-16 code units and claims to 4,096. Strings used by the schema must be nonempty. Diagnostics include codes and positions, with no raw artifact or evidence contents.
