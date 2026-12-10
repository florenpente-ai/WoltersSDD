# gold-invoice-aggregations Specification

## Purpose

Derive reproducible fiscal aggregates and data quality statistics from a traceable selection of committed Silver results for dashboard consumption.

## Requirements

### Requirement: G1 Explicit committed Silver inputs
Gold SHALL require a nonempty manifest of unique ingestion IDs and one supported Silver rules version for the entire snapshot. It SHALL read only the committed result at that version for each requested ingestion. An absent, unreadable, inconsistent, or unsafe selected result SHALL prevent publication. Gold SHALL preserve Bronze and Silver files.

#### Scenario: Select a single Silver version across the manifest
- **GIVEN** one ingestion has committed results for two rules versions and another has a result only for the selected version
- **WHEN** Gold generates a snapshot for both ingestions
- **THEN** the selected version contributes exactly one result per ingestion to both financial and quality calculations
- **AND** neither the contents nor the counts of any other version are used

#### Scenario: Refuse incomplete or unsafe input sets
- **WHEN** a selected result is absent, only staged, or available only under another version
- **THEN** generation reports `silver_result_not_found` and publishes no snapshot
- **WHEN** a selected final result is malformed, internally inconsistent, unreadable, or resolves through a managed filesystem link
- **THEN** generation fails with a sanitized storage error and publishes no snapshot

#### Scenario: Preserve the upstream layers
- **WHEN** Gold generates or retries a snapshot after successful, missing, or rejected inputs
- **THEN** Bronze and Silver artifacts remain byte-for-byte unchanged and Gold does not trigger preprocessing

### Requirement: G2 Reconciliation across ingestions
Gold SHALL group only Silver-accepted invoices by the ordinal case-sensitive normalized customer and invoice ID pair. Equal normalized invoices SHALL contribute once using the lowest ordinal ingestion ID and then source record ordinal. If any accepted values differ in a group, Gold SHALL exclude the entire group and classify it as a conflict. Rejected and duplicate Silver rows SHALL remain Silver quality outcomes.

#### Scenario: Collapse equivalent accepted copies
- **WHEN** the same normalized invoice is accepted from CSV and JSON in separate ingestions
- **THEN** Gold counts one invoice and classifies the other accepted copy as a Gold duplicate, independently of request order
- **AND** different customers or case-distinct normalized IDs remain separate identities

#### Scenario: Exclude every accepted row of a conflicting identity
- **WHEN** the selected ingestions contain two equivalent accepted copies and one differing accepted copy of the same identity, plus an unrelated accepted invoice
- **THEN** Gold counts only the unrelated invoice, reports one conflicting identity and three conflict candidates, and reports zero Gold duplicates for that conflict
- **AND** a different issue date, currency, net, VAT, or gross amount is sufficient to detect a conflict

#### Scenario: Carry Silver rejections as quality evidence only
- **WHEN** one ingestion reports Silver identity conflicts or other row rejections and a different ingestion accepts the same identity
- **THEN** only the Silver-accepted row enters Gold reconciliation and the Silver rejections are counted under their reason codes
- **AND** Gold derives no financial values or veto from the rejected rows

### Requirement: G3 Fiscal grouping and decimal totals
Gold SHALL publish invoice count and decimal sums of Silver net, tax as VAT, and total as gross per currency. It SHALL provide breakdowns within each currency by customer, issue month, effective VAT bucket, and their combined grain. Gold SHALL use the invoice issue calendar month formatted as `YYYY-MM`, without time-zone conversion, and preserve the source monetary scale without further rounding.

#### Scenario: Compute totals with both repository fixtures
- **WHEN** the CSV and JSON repository fixtures are processed in separate ingestions and selected together
- **THEN** EUR totals are two invoices, 150.00 net, 31.50 VAT, and 181.50 gross
- **AND** the January 2026 and 21.00 percent EUR breakdowns each reconcile to those totals and the customer rows contain one invoice each

#### Scenario: Keep currencies and calendar periods separate
- **WHEN** three distinct eligible invoices span EUR and USD and the December to January boundary
- **THEN** each view keeps currencies separate, and the month and combined views keep the two issue months separate
- **AND** summing each breakdown within one currency yields that currency's count and totals without binary floating-point error

#### Scenario: Publish empty financial views
- **WHEN** selected results contain no eligible invoices
- **THEN** Gold publishes empty fiscal views while still exposing quality statistics

### Requirement: G4 Effective VAT bucket
For positive net, Gold SHALL round the exact ratio 100 × VAT ÷ net once to the nearest 0.01 percentage point, with midpoint ties away from zero. Rate-bearing views SHALL group by that rounded decimal within each currency and other applicable dimensions. This is an effective invoice ratio. Zero net SHALL always use the single undefined bucket (JSON null). The bucket SHALL affect grouping only.

#### Scenario: Separate zero rate and undefined rate
- **WHEN** eligible invoices include positive net with zero VAT, zero net with zero VAT, and zero net with positive VAT
- **THEN** the positive-net invoice uses the 0.00 bucket and the two zero-net invoices use the undefined bucket while retaining their VAT and gross totals

#### Scenario: Round the percentage without changing monetary values
- **WHEN** an eligible invoice has net 200.00, VAT 42.01, and gross 242.01
- **THEN** its rate is 21.01 percent and its amounts remain exactly 200.00, 42.01, and 242.01

#### Scenario: Group by rounded effective rate
- **WHEN** three otherwise comparable invoices have net 500.00 and VAT 105.02, 105.00, and 105.03 respectively
- **THEN** the first two share the 21.00 percent bucket and the third uses 21.01 percent in both rate-bearing views
- **AND** these buckets express effective ratios without assigning any statutory tax rate

### Requirement: G5 Explainable quality statistics
Gold SHALL publish selected, completed, and document-rejected result counts, Silver row counts and reason counts, and Gold included, duplicate, conflict-candidate, and conflicting-identity counts. It SHALL count each reason code at most once per affected row and count document reasons separately. Document rejections SHALL contribute no row counts.

#### Scenario: Account for each stage without overlapping row totals
- **WHEN** the two repository fixtures and one document rejection are selected
- **THEN** Gold reports three selected, two completed, and one document-rejected result
- **AND** the ten Silver rows equal four accepted plus two duplicates plus four rejected
- **AND** the four Silver-accepted rows equal two included plus two Gold duplicates plus zero conflict candidates
- **AND** the document reason is counted once separately from row rejection reasons

#### Scenario: Count multiple reasons on one rejected row
- **WHEN** a Silver-rejected row carries two distinct reason codes and a repeated occurrence of one of them
- **THEN** the rejected-row count increases by one and each distinct reason count increases by one

### Requirement: G6 Traceable and reproducible snapshots
Gold SHALL derive a stable snapshot ID from the canonical manifest and Gold rules version. It SHALL persist source references with Silver version, result fingerprint, Bronze checksum and source format, and keep each accepted candidate's source ordinal and Gold decision, including the representative reference for duplicates. Identical replay SHALL return the stored result. A changed input under a committed snapshot ID SHALL fail without overwriting it.

#### Scenario: Replay and regenerate deterministically
- **GIVEN** a snapshot has been generated
- **WHEN** the caller permutes the same ingestion IDs and retries after restart, or rebuilds from the same committed inputs into an empty Gold root
- **THEN** Gold yields the same snapshot ID, ordered views, statistics, and lineage
- **AND** changing the selected scope, Silver version, or Gold rules version yields a distinct snapshot ID

#### Scenario: Trace a counted invoice and excluded accepted candidates
- **WHEN** an operator follows persisted decision references for an included, duplicate, or conflicting accepted candidate
- **THEN** the references resolve to the original accepted logical ordinal in the selected Silver result and its Bronze ingestion checksum
- **AND** the duplicate also references its counted representative and conflict candidates share an identifier within the snapshot

#### Scenario: Detect incompatible replay
- **GIVEN** a snapshot has already been published
- **WHEN** a selected final Silver result with the same ingestion ID and version now has a different fingerprint
- **THEN** generation fails with a sanitized storage error and the earlier snapshot remains available unchanged

### Requirement: G7 Atomic and bounded generation
Gold SHALL make the complete snapshot visible atomically and allow at most one publication for each snapshot ID across processes. Failure or cancellation before publication SHALL leave no visible snapshot and allow retry. Gold SHALL bound request size and processing work, and propagate cancellation through reads, calculation, and staging.

#### Scenario: Publish once across independent processes
- **WHEN** two processes generate the same snapshot concurrently
- **THEN** one creates the snapshot and the other returns the same committed result
- **AND** concurrent readers see either absence or the complete snapshot

#### Scenario: Retry after cancellation or write failure
- **WHEN** generation is interrupted before publication
- **THEN** no snapshot is retrievable and a later admissible attempt can publish it
- **WHEN** publication completed before a response was lost
- **THEN** the same command returns the committed snapshot on retry

#### Scenario: Reject excessive input and work
- **WHEN** generation exceeds 16 KiB of request data, 100 selected ingestions, 64 MiB per selected Silver result, or 100,000 total Silver rows
- **THEN** the API returns HTTP 413 and publishes no snapshot
- **AND** invalid or repeated ingestion IDs are rejected before storage access

### Requirement: G8 Local dashboard and orchestration API
Gold SHALL expose generation and snapshot reads only to direct loopback clients in Development. Read responses SHALL be tied to a single immutable snapshot and SHALL exclude source content, rejected values, and row-level lineage. The API SHALL document route contracts in Development OpenAPI and use sanitized, correlated errors and privacy-safe diagnostics.

#### Scenario: Generate and query a committed snapshot
- **WHEN** a permitted client posts `silverRulesVersion` and `ingestionIds` to `/api/gold/snapshots/v1`
- **THEN** creation returns HTTP 201 and a matching replay returns HTTP 200 with the snapshot ID, Gold and Silver versions, source count, and a Location
- **AND** GET at `/api/gold/snapshots/v1/{snapshotId}` returns that summary, and GET at its `/aggregates` and `/quality` subroutes returns the corresponding views, each with the snapshot ID
- **AND** aggregate responses encode monetary amounts and defined VAT rates as invariant two-decimal JSON strings, include invoice counts as integers, and use JSON null for the undefined rate
- **AND** the Development OpenAPI document describes the operations and their supported responses

#### Scenario: Distinguish invalid requests, missing data, and deployment boundaries
- **WHEN** a permitted client submits an invalid manifest, an unsupported Silver rules version, or a malformed snapshot ID
- **THEN** the API returns HTTP 400 without storage access
- **WHEN** a permitted client uses an unknown Gold version, requests an unknown well-formed snapshot ID, or requests generation with a missing selected Silver result
- **THEN** the API returns HTTP 404
- **WHEN** a caller uses a Gold route outside Development or through a non-loopback peer
- **THEN** the route returns HTTP 404 without storage access

#### Scenario: Keep private evidence and identifiers out of diagnostics
- **WHEN** processing succeeds, rejects a request, observes cancellation, or encounters a storage error
- **THEN** diagnostics omit raw payloads, rejected values, invoice and customer IDs, ingestion and snapshot IDs, filenames, query strings, credentials, and physical paths
- **AND** unexpected failures before response headers return sanitized HTTP 500 with a trace ID under the existing diagnostics contract
