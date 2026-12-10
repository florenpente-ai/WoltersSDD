# Design

## Context

Bronze exposes an Application read operation that returns committed metadata and an owned stream. It validates the stored pair and recorded length before opening the source. It leaves checksum verification to the consumer. Silver can reuse this entry point without depending on the local Bronze layout or the Bronze HTTP routes. See the [proposal](proposal.md) and [Silver contract](specs/silver-invoice-processing/spec.md).

## Goals / Non-Goals

**Goals.** Make the v1 rules explicit, keep the same results across retries, and let an orchestrator submit a stable processing request without moving invoice bodies through its control plane.

**Non-goals.** Maintain a global invoice registry, resolve corrected invoices across ingestions, or implement an orchestration service.

## Decisions

### Boundaries and verification

Application coordinates Bronze reads, verification, parsing, classification, and publication. Keep the normalized invoice, exact total check, and invoice identity rules in Domain where they can be tested independently. Use the existing Bronze read operation and one Application port for loading and conditionally publishing Silver results. Infrastructure implements it with local files. The existing API composition root registers the use case and maps transport status codes. Keep the current project references and shared sanitized diagnostics.

Process one active request per API process using a cancellable gate. Read the Bronze stream once into a bounded private memory snapshot, incrementally computing SHA-256 and counting bytes. Compare against both metadata values before decoding the snapshot or looking up a cached result. Parse the verified snapshot itself to avoid a second open with different bytes. This approach supports non-seekable readers and keeps the MVP free of a second temporary input file. Public `GET` reads historical Silver output independently of the current health of Bronze.

Use defaults and supported maxima of 10 MiB for `Silver:MaxInputBytes` and 10,000 logical records for `Silver:MaxRecords`. Allow positive lower values, require valid configuration, and apply the byte bound while reading even if the recorded size is incorrect. Apply the record bound during parsing and to the stored total when replaying a completed result. Limit JSON nesting to 64. Oversized files or record counts return 413 without caching a result. The host can admit a subsequent retry after a permissible configuration increase. A structurally unreadable Bronze pair fails through the existing safe 500 path. An integrity mismatch on a readable snapshot returns 422 and does not create or replace a result.

### Parsing and record evidence

Accept strict UTF-8 with an optional leading UTF-8 BOM. Hash the raw bytes, then remove the BOM for parsing. Classify the document using Bronze format metadata. Keep parse and classification outcomes provisional until the parser reaches a valid end of document.

| Input | v1 interpretation |
| --- | --- |
| CSV | Comma-delimited, with the seven exact sample column names in any order. Missing, duplicate, or extra headers reject the document. Honor CSV quoted fields, doubled quotes, and embedded newlines. Ignore standalone blank lines outside quoted fields. A fully delimited row with a different column count is a record rejection. A lexical quoting error with unreliable record boundaries rejects the document. |
| JSON | Strict JSON array. Each element must be an object with the sample's case-sensitive field names. A non-object element or an object with duplicate or unknown properties is a record-shape rejection. Missing or null fields on a well-shaped record produce required-field rejections. Invalid document syntax, nesting beyond the limit, a non-array root, and invalid encoding reject the document. |

Use a bounded, quote-aware CSV reader to preserve all characters inside a quoted field, including empty physical lines and their original line separators. The framework `TextFieldParser` can skip those lines while reading a multiline quoted field. A broken multiline quote can consume several apparent records, so reject the document when the reader cannot establish a trusted boundary. Use `System.Text.Json` for JSON. In a valid JSON array, each element already has a trusted boundary, so an invalid element can be rejected and later elements still processed. A header-only CSV or empty JSON array is a valid zero-record input. A zero-byte or whitespace-only document has no parseable root or header and is rejected.

Use a 1-based ordinal after the CSV header, excluding ignored standalone blank lines, or within the JSON array. Count a multiline row or a nested JSON element once. Store rejected CSV records as their ordered decoded field values with the document header order, and rejected JSON records as the original element text. Bronze retains the exact original bytes, including CSV quote syntax. Document-level failures store a stable reason without fragments of the source document.

### Canonical invoice and classification rules

| CSV column | JSON and Silver field | Validation and normalization |
| --- | --- | --- |
| `invoice_id`, `customer_id` | `invoiceId`, `customerId` | Required strings. Trim surrounding whitespace, preserve case, and require 1 to 128 characters with no control characters. |
| `issued_on` | `issuedOn` | A real Gregorian calendar date in exact `yyyy-MM-dd` form, with no timezone conversion or dependency on the current clock. |
| `currency` | `currency` | Trim surrounding whitespace. Require three ASCII letters and normalize to uppercase. This MVP checks syntax and performs no exchange-rate or tax-table lookup. |
| `net_amount`, `tax_amount`, `total_amount` | `netAmount`, `taxAmount`, `totalAmount` | Require CSV decimal text or JSON numbers. Use invariant decimal with a dot separator, at most two fractional digits, and a range from zero to 999999999.99 inclusive. Reject signs, grouping separators, exponents, and other coercions. Emit canonical two-decimal JSON numbers. |

Check that `totalAmount == netAmount + taxAmount` using `decimal`. Validate the lexical precision before numeric conversion and use no rounding. Use stable codes such as `invalid_record_shape`, `required_field`, `invalid_identifier`, `invalid_date`, `invalid_currency`, `invalid_amount`, `total_mismatch`, and `invoice_identity_conflict`. Include the canonical field name when applicable. Collect field errors in canonical field order. Evaluate the total only after the amount fields are valid.

Group only valid records by the ordinal, case-sensitive pair `(customerId, invoiceId)`. Equal normalized fields form an exact duplicate group. Accept its earliest ordinal and retain links from the other occurrences. If any normalized field differs, reject the entire group and retain its original records. Grouping before deciding acceptance avoids silently selecting a winner based on input order. A global first-writer rule would depend on ingestion arrival order and require durable cross-ingestion coordination. The proposed MVP keeps identity classification within each input and preserves separate results for separately committed ingestions.

### Storage and publication

| Option | Trade-off |
| --- | --- |
| **Local JSON result per ingestion and rules version** | Human-readable, supports nested reasons and record evidence, and can be published as a single file with existing framework APIs. Reading an entire result costs more as data grows. Use for the bounded MVP. |
| **Parquet** | Columnar storage and compression suit later analytical scans. Mixed record outcomes and rejection evidence require an explicit column schema or separate datasets, a writer dependency, and a publication contract across artifacts. Revisit when scan volume warrants it. [Apache Parquet overview](https://parquet.apache.org/docs/overview/) |
| **Relational storage** | Transactions and uniqueness constraints suit indexed queries and cross-ingestion reconciliation. A database, provider, and schema require setup and migrations. Revisit when query or coordination requirements justify them. |

Use a separate configurable absolute `Silver:RootPath` with a default under the user's local data directory at `FiscalDataPlatform/silver`. Reject overlap with Bronze in either direction and use the same private-root constraints and link checks. Stage one UTF-8 result in the final file's directory, close it, and check cancellation. Publish through a no-overwrite move on Windows or atomic hard-link creation on Unix. The native Unix operation fails if the final name exists and avoids the race between the absence check and rename in the framework's Unix file move. Delete the temporary name after publication. If the operation is unsupported by the volume, fail without copying into the final name. Readers see only published files. If another attempt wins, load the complete winner, validate its identity and recorded source digest, and return it. Clean abandoned staging with the host stopped. A process crash before publication leaves the result absent, and a crash after publication allows retry to recover the existing result.

Use ingestion ID plus rules version as the resource identity, and store the verified source SHA-256 in the result. A stored result with a different verified source digest signals an immutable-input conflict and is preserved. Keep timestamp, culture, and current environment out of record classification and serialized results. Order each outcome collection by source ordinal. Persist either a completed result with counts and outcome collections or a document rejection with a stable document reason and no counts or outcome collections. A failed integrity check, safety limit, cancellation, or storage error is not a terminal published result.

The result contains `ingestionId`, `rulesVersion`, `sourceSha256`, `sourceFormat`, and `status` (`completed` or `document_rejected`). A completed result has `counts` with `total`, `accepted`, `duplicates`, and `rejected`, plus `accepted`, `duplicates`, and `rejected` arrays. Accepted entries pair `sourceOrdinal` with a normalized invoice. Duplicate entries pair `sourceOrdinal` with `acceptedSourceOrdinal`. Rejections carry `sourceOrdinal`, record evidence, and a list of reasons with code and optional canonical field. A document rejection has a `documentReason` code such as `invalid_encoding`, `invalid_csv_header`, `invalid_csv_syntax`, `invalid_json_syntax`, or `invalid_json_root`. Include the CSV header order in completed CSV results so rejected field lists can be interpreted.

### Local API and orchestration contract

Both operations address `/api/silver/ingestions/{ingestionId}/processing/v1`. Accept the canonical 64-character lowercase hex ingestion ID defined by Bronze. The MVP operates synchronously over bounded inputs. Reuse the direct loopback Development gate, ASP.NET Core cancellation and Problem Details, and safe request summaries.

| Operation or outcome | Response |
| --- | --- |
| Bodyless `POST`, completed | HTTP 201 on new publication or 200 when reusing an existing result. Both supply the result Location and a small JSON summary with `ingestionId`, `rulesVersion`, `sourceSha256`, `status`, and counts. |
| `POST`, document rejected | HTTP 422 with safe Problem Details code `invalid_document` and the result Location. Repeat requests return the same terminal outcome after source verification. |
| `POST`, other failures | HTTP 400 for malformed IDs or unexpected request bodies, 404 for absent sources or inaccessible routes, 413 for processing bounds, 422 with `bronze_integrity_mismatch` for a mismatched verified source or published digest, and sanitized 500 for unexpected I/O or unreadable committed entries. |
| `GET` | HTTP 200 with the published result, including a terminal document rejection, or 404 when no result exists. |

The versioned command, stable result URI, bounded summary, and retry-safe outcomes form the future Azure Data Factory contract. A secured adapter can submit the same identity and retry after a timeout or temporary service failure. It can stop on terminal document or integrity errors and retrieve details separately. Verify network access, identity, request-body conventions, timeouts, retry policy, and output limits before enabling a Web Activity. Keep detailed record results outside the orchestration response. [Azure Data Factory Web Activity](https://learn.microsoft.com/en-us/azure/data-factory/control-flow-web-activity)

## Risks / Trade-offs

- **Bounded buffers and flat JSON limit throughput.** Start with one active run, bounded byte and record counts, and correlation metrics for duration, outcome, and counts. Revisit storage and concurrency with measured workloads. Log stable codes and counts without exposing raw invoice values, filenames, query strings, credentials, or paths.
- **Local publication depends on the volume.** Verify cancellation, directory and link restrictions, and atomic publication on Windows and a Linux Docker-local volume. ADLS Gen2 would require separate checks for conditional publication, permissions, interruption, and retries.
- **Future cloud access changes operating cost.** Estimate Bronze read volume, repeated hashing, retained results, storage requests, and pipeline activity charges before provisioning. The MVP requires no cloud resources.

## Migration Plan

Start with existing Bronze data and an empty private Silver root. Document the v1 contract, sample outcomes, local bounds, and safe cleanup. Roll back by disabling the Silver routes and preserving the Bronze and Silver roots.
