# Design

## Context

Silver v1 commits one JSON file per ingestion at `<ingestionId>/v1.json`. Its current result store selects the hard-coded rules version and its result contains accepted normalized invoices, duplicate references, and rejected evidence. An unrecoverable document carries a reason without row outcomes. See [the proposal](proposal.md) for scope and [the Gold delta](specs/gold-invoice-aggregations/spec.md) for acceptance behavior.

Bronze can store the same bytes under different ingestion IDs. Silver reconciles each ingestion independently and accepts an ordinal case-sensitive pair of customer and invoice IDs as its identity. The normalized invoice contains an issue date, currency, and net, tax, and total amounts.

## Goals / Non-Goals

**Goals**

- Run identical fiscal rules from the local API and a future orchestrator using an explicit replayable command.
- Preserve the existing repository dependency direction and local filesystem publication guarantees.
- Let API readers pin related aggregate and quality requests to one committed result.

**Non-Goals**

- Implement incremental refresh, a mutable latest pointer, cross-snapshot rollups, or a scheduler.
- Introduce statutory VAT classification, exchange rates, invoice corrections, or relational persistence.

## Decisions

### Input scope and version selection

The application command carries the Gold rules version, one Silver rules version, and a nonempty list of ingestion IDs. Validate the Gold API version and bind it into the command. Validate the Silver version against an explicit supported allowlist, initially `v1`, and validate canonical lowercase ingestion IDs using the existing format. Reject repeated IDs. Ordinal sorting establishes a canonical manifest. A report covers exactly that manifest and its fiscal views must be consumed independently of other snapshots.

A version-aware, read-only Silver adapter will reuse the existing committed-path checks and the v1 JSON codec. It will validate the requested ingestion and rules version, source checksum and format, status and counts, valid normalized accepted values, and source ordinal and duplicate-reference consistency. The projection delivered to Gold contains source provenance, accepted invoices and their ordinals, Silver counts, and reason codes. Existing v1 serialization and routes retain their contracts. Future versions register supported read behavior explicitly.

Exact version selection keeps the report consistent and makes a partially reprocessed dataset visible as a missing input. Automatic discovery or per-ingestion latest selection would require explicit catalog and cutoff semantics and could produce different results on replay. A document rejection is a committed result and contributes to quality statistics.

### Reconciliation and fiscal arithmetic

Keep the reconciliation policy, date bucketing, effective-rate derivation, and decimal arithmetic in the core. The application use case coordinates reads, decision creation, and publication through storage ports. HTTP binding, status mapping, and dependency injection stay in API. JSON, file hashing, path validation, and atomic publication stay in Infrastructure.

For each normalized identity, compare the whole accepted invoice by value. Select the ordinal-first source reference when values agree. Exclude all accepted candidates when values differ. Silver-rejected rows enter Gold only through counters and ordered reason tallies. The current Silver result has no normalized identity on a rejected outcome, so a Silver-local identity conflict cannot veto a separate accepted candidate in Gold. Inferring such a veto from rejected evidence would require a new upstream contract and could revive invalid or ambiguous fields. A latest-wins policy would also require an explicit correction marker or trustworthy precedence.

Use the Silver issue date's calendar month and sum Silver's exact two-decimal amounts with `decimal`. Maintain separate currency totals and the customer, month, effective VAT and combined breakdowns within each currency. The effective VAT rate is the observed invoice-level ratio `100 × VAT ÷ net`. It carries no statutory classification and makes no assumption about tax lines or legally applicable rates.

For positive net, convert the exact Silver amounts to integer cents represented as decimals. Divide `10,000 × VAT cents` by net cents using an integral quotient and an exact remainder. Round to the nearest integer, incrementing when twice the remainder is at least the denominator, then divide by 100. This rounds once to 0.01 percentage point, with exact midpoint ties away from zero. Group by that rounded decimal in both rate-bearing views, within currency and any remaining dimensions. Serialize a defined rate with two fixed decimal places. For any zero net, including when VAT is positive, use the same undefined bucket represented by JSON null. Positive net with zero VAT belongs to 0.00. All eligible amounts contribute unchanged, including in the undefined bucket.

### Snapshot identity and publication

Use lowercase SHA-256 of a fixed UTF-8 manifest encoding as the snapshot ID. The encoding is the literal `gold-snapshot`, the Gold version, the Silver version, then the sorted ingestion IDs, one ASCII line per field with LF including after the last line. All input fields have restricted formats. Capture the SHA-256 of each committed Silver JSON artifact over the same read used for parsing, together with the Silver result's ingestion ID, rules version, Bronze source SHA-256, and source format. Verify the selected results and compare the manifest and fingerprints on replay or publication contention. The fingerprint verifies that an earlier report still refers to the same committed input. It does not replace the private storage trust boundary.

Persist one versioned JSON snapshot containing the canonical manifest, input fingerprints, aggregate views, quality statistics, and internal lineage. Keep source references as ingestion ID and ordinal, joined to the stored manifest for version and provenance. Use the first candidate reference as the deterministic group reference for each conflict and as the counted reference for an equivalent group. No raw evidence is persisted in Gold. Explicit stable sorting applies to sources, breakdown keys, quality reason codes, and decision references. Omit timestamps and machine-specific values from the snapshot content.

Store the result under a separate private, absolute `Gold:RootPath` using version and snapshot ID as path components. Reject root overlap with Bronze or Silver. Generalize the existing Silver `AtomicFilePublication` primitive for shared Infrastructure use and reuse the storage path checks. Stage a complete file in the final directory, close it, check cancellation, then publish without overwrite using the existing Windows move or Unix hard-link handling. The successful publication is the commit boundary. A losing writer validates and returns the winner. Managed-path links and unsupported filesystem behavior fail closed. Keep temporary files invisible and clean owned staging files on failure where possible. One file gives a single visibility boundary for fiscal, quality, and lineage data and makes same-ID retries independent of process locks. Separate files would need an extra publication manifest or transaction.

### API, processing limits, and diagnostics

Use the stable resource routes in G8. The summary contains `snapshotId`, `goldRulesVersion`, `silverRulesVersion`, and `sourceCount`. The aggregate resource contains `snapshotId` and arrays `totalsByCurrency`, `byCustomer`, `byMonth`, `byVatRate`, and `byCustomerMonthVatRate`. Rows carry `currency`, the relevant grouping keys (`customerId`, `month`, `vatRate`), and `invoiceCount`, `netAmount`, `vatAmount`, and `grossAmount`. Fixed-scale string amounts and VAT rates preserve decimal values at the JavaScript boundary. The quality resource contains `snapshotId` and counts grouped by source results, Silver row outcomes and rejection reasons, and Gold decisions. Document and row reasons use separate collections of reason codes and counts.

Validate the command before storage I/O and enforce the request and processing limits in G7 for the local path. Read selected Silver results sequentially using cancellable I/O and per-file byte limits. Retain the compact projection and reconciliation state in memory under the total row limit. Check cancellation between inputs and in processing loops. Admit one active generation per host using a cancellable gate to bound concurrent memory use. Cross-process correctness depends on atomic publication. A dashboard GET reads a committed snapshot directly and is independent of the generation gate and upstream availability.

Use the existing Development and direct-loopback checks, sanitized Problem Details, and abort behavior. Restrict telemetry to operation names, duration, bounded outcome tags, and aggregate counters through OpenTelemetry-compatible activities and metrics. Keep payloads, identifiers, query strings, and filesystem paths out of traces, metrics, and logs. Private lineage stays in the Gold artifact for operators. Dashboard responses include only the data and customer grouping keys needed for reporting.

### Future Azure Data Factory integration

Use the same application command and snapshot identity in a future job entry point. An orchestrator supplies the exact source manifest only after the selected Silver results have committed. The result provides the snapshot ID, publication or replay outcome, and summary. Stable error categories distinguish invalid input or limits, missing inputs, storage failures, and cancellation so a future job adapter can map retry policy. This contract does not require making the local Development routes externally reachable.

Azure verification must establish final-object visibility, conditional creation and concurrent retry behavior for the selected ADLS Gen2 API, identity and least-privilege access, and cancellation and timeouts at the orchestration boundary. ADF activity runs, execution compute, storage transactions and retained versions can incur costs. Verify those costs and agree on limits in a separately approved cloud change.

## Risks / Trade-offs

- Explicit manifests can omit an ingestion if a caller builds the list incorrectly. Return the selected source count and preserve the exact manifest for review and replay.
- Conflicts reduce reported totals until the source scope is replaced or a correction policy is agreed. Surface excluded candidates and conflicting identities in quality statistics.
- Effective VAT buckets can group different statutory treatments. Name the rate as effective in the API description and preserve the undefined category.
- Full rebuilds and single-file reads cost more as data grows. Bound work for the local workflow and use telemetry and tests to inform any later partitioning or retention design.

## Migration Plan

Run the new Development API with an initially empty Gold root. Generate the first snapshot from existing v1 results without migrating upstream files. Rollback consists of running the previous application version while retaining all committed artifacts. Later Gold rules versions use independent snapshot IDs so existing pinned results remain addressable by a compatible reader.
