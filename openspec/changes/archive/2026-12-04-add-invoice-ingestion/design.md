# Design

## Context

The existing .NET 10 solution has a single ASP.NET Core composition root, centralized Problem Details, and xUnit coverage for the project graph and request diagnostics. Application, Domain, and Infrastructure have no invoice-processing code. See the [proposal](proposal.md) and [Bronze contract](specs/bronze-invoice-ingestion/spec.md).

## Goals / Non-Goals

**Goals.** Give later use cases a stable ingestion ID and an exact raw stream. Keep admission, retries, and retrieval consistent across storage adapters. Exercise the supported local workflow without cloud dependencies.

**Non-Goals.** Introduce a database, invoice domain model, file parser, or cloud adapter. Defer authenticated or proxied serving and cross-host shared storage.

## Decisions

### Application owns the workflow

Use Application use cases for ingesting an upload, reading metadata, and opening content. Application owns format and filename policy, the byte-limit check, ID assignment, metadata creation, and retry outcomes. Domain has no invoice rules to implement in this change. HTTP header decoding, endpoint access checks, status mapping, and stream response disposal stay in API. Infrastructure implements the Application storage port. This follows the existing dependency graph and gives future processors the same Application contract without an HTTP or filesystem dependency.

Use one storage port for conditional publication, lookup, and opening an owned readable stream by ingestion ID. Publication accepts a callback that writes to a staging stream and returns metadata after the copy completes. The port returns a published result or the existing committed metadata alongside the attempted metadata. That keeps stream counting, hashing, and replay comparison in Application and filesystem staging in Infrastructure. Lookups distinguish an absent entry from a corrupt one. Streams need only support sequential reads or writes. Avoid generic repositories, cloud SDK types, local paths in return values, and an independent metadata database with a second commit step.

### Local HTTP and metadata contracts

Use a binary request body so a client can stream a file directly. This avoids multipart parsing and buffering and allows the server to count the exact payload bytes with a single bounded stream copy. Bind the documented local launch to loopback. Map the routes only in Development and check the direct connection address before reading a request or contacting storage. Use the actual peer address, including IPv4-mapped loopback, and do not trust forwarding headers. Reverse proxies and nonlocal exposure require a separate access design.

| Route | Request and success response |
| --- | --- |
| `POST /api/bronze/ingestions` | `Content-Type: application/octet-stream` and an absent or identity `Content-Encoding`. Require exactly one `X-Invoice-Filename` and one `Idempotency-Key`. Return HTTP 201 and a metadata `Location` for the first publication. Return HTTP 200 and the original metadata for a matching replay. |
| `GET /api/bronze/ingestions/{ingestionId}` | Return HTTP 200 with the published metadata as JSON. |
| `GET /api/bronze/ingestions/{ingestionId}/content` | Return HTTP 200 with `application/octet-stream`, exact content length, and an attachment name built from the ID and declared extension. Stream the original bytes. |

Encode the filename header value as UTF-8 percent encoding, leaving only URI unreserved ASCII characters unescaped. Decode exactly once and reject invalid escapes or UTF-8. Require a single basename with a nonempty stem and at most 255 UTF-8 bytes. Reject dot-only path segments, leading or trailing whitespace, control characters, separators, and colon. Keep the decoded name unchanged in metadata. Use the final extension, compared case-insensitively, to select `csv` or `json`. A supported extension admits opaque bytes, including an empty body or malformed document. Treat the filename, extension, and body as untrusted input.

Accept an RFC UUID v4 in hyphenated form for `Idempotency-Key`. Normalize it to canonical lowercase before use. Application assigns the ingestion ID as lowercase SHA-256 hex of the ASCII prefix `fiscal-bronze-v1:` followed by the canonical key. This gives a stable lookup ID after a lost response without a second index. The ID is independent of the content checksum and carries no authorization. Accept only the canonical 64-character lowercase hex form on reads. Verify the key and input before accessing storage. Store the canonical key privately with the entry to distinguish a theoretical ID collision from a replay.

| Public metadata field | Meaning |
| --- | --- |
| `ingestionId` | Stable, opaque identifier for both retrieval routes. |
| `originalFileName` | Accepted decoded name, preserving spelling and case. |
| `ingestedAtUtc` | Server UTC time in ISO 8601, assigned after reading the payload and before publication. |
| `format` | Declared `csv` or `json`. |
| `sizeBytes` | Exact payload byte count as a JSON integer. |
| `sha256` | Lowercase hex SHA-256 of the entire original payload. |

Use `Bronze:MaxUploadBytes`, a positive integer with a default of 10 MiB (10,485,760 bytes). Reject an oversized declared length before opening staging. Count bytes and hash incrementally during the copy, including when there is no declared length. Stop at the first excess byte and publish nothing. Configure the Kestrel request-body limit for the upload before reading the body and keep the Application check authoritative for non-HTTP callers and test hosts. [Kestrel request-body limits](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/security-considerations?view=aspnetcore-10.0)

Return 400 for invalid headers or identifiers, 404 for absent entries and inaccessible routes, 409 for conflicting replays, 413 for excess bytes, and 415 for unsupported format, media type, or content coding. Use safe Problem Details for endpoint-mapped errors and the existing unexpected-failure handler for storage failures before response headers. A transport-level rejection may occur before the endpoint and does not publish an ingestion.

### Filesystem publication and retries

Use a configurable `Bronze:RootPath` with a default of `FiscalDataPlatform/bronze` under the application's per-user local data directory. Require an explicit private absolute path if the host has no per-user data directory. If choosing a path inside the repository for local work, use its ignored `.local/bronze` directory. Place staging and committed entries under that private root on the same supported local volume. Under `committed/<ingestionId>/`, use fixed filenames `content.bin` and `metadata.json`. Store the public metadata and the canonical key in the sidecar. Generate per-attempt staging names independently of user input. Directory names and filenames used for disk access come from these fixed names and validated service IDs.

1. Copy the request into its own staging entry with asynchronous streams and the caller's cancellation token. Compute size and checksum during the copy. Write and close the raw and metadata files before publication.
2. Check cancellation immediately before publishing. Publish the entire directory with a same-volume, no-overwrite rename. Readers look only in the committed tree. Do not copy files into the committed tree as a fallback. The short synchronous directory operation is the commit boundary.
3. If another attempt already committed the destination, read the winner and compare the normalized key, original filename ordinally, declared format, size, and SHA-256 against the attempt. Return the original metadata for a match or a conflict with no overwrite. Compare only after the current upload has passed admission and size checks. A new key creates a separate entry for identical bytes. Replaying a successful call still consumes the input stream to detect conflicts.
4. On pre-commit errors and aborts, clean the current staging entry on a best-effort basis without touching committed content. A crash can leave staging entries that remain unreachable. Document cleanup with the host stopped. A disconnect after commit leaves the ingestion intact and the client can recover it with the same key.

Check the committed pair before returning either representation. Validate stored metadata, including the ID and recorded length against the file, and report a safe storage error for an incomplete or inconsistent entry. Raw retrieval streams from an opened handle and transfers disposal to the caller. The checksum lets downstream consumers verify contents without a second full read on every retrieval. If a read fails after headers begin, terminate the stream under the existing API policy.

### Storage safety and diagnostics

Canonicalize and validate the configured root and resolve paths using fixed segments and validated IDs. Check path containment using a directory boundary and platform-appropriate path comparison. Reject symlinks, junctions, reparse points, and unexpected file types along managed paths before using them. Keep the root outside served static files, private to the application account, and unavailable to HTTP callers. Tests cover filesystem links supported by the test host. The trust boundary requires other local principals to have no write access to the root or its parents. Path checks cannot protect against a privileged process replacing directories concurrently.

Pass `RequestAborted` to the use cases, the storage port, and response streaming. Register lightweight `ActivitySource` and `Meter` signals compatible with OpenTelemetry for outcome, duration, and processed bytes. Use low-cardinality outcome and format tags and correlate unexpected failure through the existing trace ID and handler. Do not attach body data, filenames, import keys, credentials, checksums, or storage paths. Leave exporters and cloud telemetry configuration for later work.

Filter the host's informational request events, which include the raw URL, and retain host warnings and errors. Use the built-in HTTP logging middleware for one request summary with the method, response status, and elapsed time. The summary omits URLs, headers, and bodies.

## Risks / Trade-offs

- **Raw storage grows with submissions.** A size cap bounds each upload. Separate submissions intentionally retain their own bytes. Keep staging on the target volume, document disk monitoring and stopped-host cleanup, and defer retention rules for committed entries.
- **Local publication relies on filesystem behavior.** Support a private local volume with verified no-overwrite directory publication. Shared volumes and guarantees across sudden power loss require separate verification.
- **An ADLS Gen2 adapter needs its own contract verification.** The hierarchical namespace offers atomic directory operations. Verify destination overwrite conditions, concurrent retries, interrupted writes, identity and ACLs, and reader visibility before use. Quantify staged and retained bytes, operation counts, and data transfer before provisioning. No Azure credentials, SDK, resources, or paid checks are part of this proposal. [Hierarchical namespace](https://learn.microsoft.com/en-us/azure/storage/blobs/data-lake-storage-namespace) · [Storage costs](https://learn.microsoft.com/en-us/azure/storage/common/storage-plan-manage-costs)

## Migration Plan

Start with an empty private local root and document the Development loopback configuration, upload and retrieval examples, and retry behavior. Verify both existing test suites and smoke-test streaming on local Kestrel. Roll back by removing the new routes and adapter while keeping committed data available for a later redeploy.
