# silver-invoice-processing Specification

## Purpose

Turn verified Bronze invoice files into reproducible, traceable Silver results while preserving the original evidence.

## Requirements

### Requirement: Verified immutable Bronze source
Silver SHALL read only committed Bronze entries and verify the full byte count and SHA-256 against Bronze metadata before interpreting any record or returning a previously published result from a processing request. Silver SHALL leave Bronze metadata and payload unchanged.

#### Scenario: Verify the original bytes before parsing
- **GIVEN** a committed Bronze ingestion whose bytes match its metadata
- **WHEN** Silver processes it
- **THEN** Silver parses the verified bytes using the recorded format and leaves the Bronze entry unchanged

#### Scenario: Reject a checksum mismatch even after a successful run
- **GIVEN** a committed Bronze ingestion whose readable payload changed without changing length
- **WHEN** Silver is asked to process it, including when a Silver result already exists
- **THEN** the request returns HTTP 422 with `bronze_integrity_mismatch` before parsing and publishes no result for the mismatched input
- **AND** an earlier result remains retrievable as the historical result of its verified source

#### Scenario: Reject unavailable Bronze input
- **WHEN** the requested ingestion is absent or exists only in Bronze staging
- **THEN** processing returns HTTP 404 and publishes no Silver result
- **WHEN** Bronze cannot read the committed payload or metadata because the pair is incomplete or inaccessible
- **THEN** processing returns a sanitized HTTP 500 and publishes no Silver result

### Requirement: Recoverable parsing and document rejection
Silver SHALL parse UTF-8 CSV with a header and UTF-8 JSON with a top-level array, accepting an optional UTF-8 BOM. It SHALL retain valid records when an invalid record has a reliable boundary. Invalid encoding, an invalid CSV header, broken CSV quoting with unreliable boundaries, or invalid JSON document syntax SHALL produce a document-level rejection with no partial row outcomes.

#### Scenario: Process both repository fixtures
- **WHEN** Silver processes `samples/bronze/invoices.csv` or `samples/bronze/invoices.json` in its own committed ingestion
- **THEN** each result reports five records, two accepted, one duplicate, and two rejected
- **AND** the invalid total and malformed record have separate rejection reasons and the valid neighbors remain accepted

#### Scenario: Recover past a malformed record with known boundaries
- **WHEN** a well-delimited CSV record has the wrong number of columns or a valid JSON array contains an element that is not an invoice object, followed by a valid record
- **THEN** Silver rejects that record with `invalid_record_shape` and processes the later record with its original source position

#### Scenario: Reject an unrecoverable document as a unit
- **WHEN** input has invalid UTF-8, an invalid CSV header, ambiguous CSV quoting, malformed JSON syntax, or a JSON root other than an array
- **THEN** processing returns HTTP 422 with `invalid_document` and publishes a retrievable document-level rejection with a stable reason
- **AND** Silver publishes no provisional records or record counts, even when a valid prefix could be read

#### Scenario: Complete a valid document with no records
- **WHEN** Silver processes a valid CSV header without data records or a valid empty JSON array
- **THEN** Silver publishes a completed result with all counts zero

### Requirement: Normalized and validated invoices
Silver SHALL normalize required invoice and customer IDs, issue date, currency, net amount, tax amount, and total amount from both formats. It SHALL use invariant calendar and decimal rules, reject negative or out-of-range amounts and excessive precision, and require the total to equal net plus tax exactly.

#### Scenario: Normalize equivalent CSV and JSON records
- **WHEN** equivalent record values are processed from CSV and JSON
- **THEN** both formats produce the same normalized fields, with trimmed identifiers, an ISO calendar date, uppercase currency, and decimal monetary values

#### Scenario: Reject invalid values with stable reasons
- **WHEN** a record has missing required data, an impossible date, invalid currency syntax, an invalid monetary amount, or an inconsistent total
- **THEN** Silver rejects that record with the applicable field or total reason and preserves its source evidence

#### Scenario: Calculate exact decimal totals
- **WHEN** net is 0.10, tax is 0.20, and total is 0.30
- **THEN** the total check succeeds
- **WHEN** an input has more than two fractional digits or a provided total differs by one cent
- **THEN** the record is rejected without implicit rounding

### Requirement: Deterministic identity classification
Within one ingestion, Silver SHALL group validated records by the normalized pair of customer ID and invoice ID, using ordinal case-sensitive comparison. For equivalent normalized records it SHALL accept the earliest source record and mark the others duplicate. For differing normalized records with the same identity it SHALL reject every validated member of that group.

#### Scenario: Retain the earliest exact duplicate representative
- **WHEN** identical normalized invoices with the same identity appear at different source positions
- **THEN** Silver accepts the lowest source ordinal and records each later duplicate with a reference to that accepted record

#### Scenario: Reject every member of a conflicting identity
- **WHEN** valid invoices sharing an identity have distinct normalized values, including when one variant is repeated
- **THEN** all valid members of that identity group are rejected with `invoice_identity_conflict`
- **AND** the outcome counts are independent of record order and unrelated valid identities are still accepted

#### Scenario: Keep classification within the ingestion
- **WHEN** the same normalized invoice appears in two separately committed ingestions
- **THEN** Silver evaluates each ingestion independently
- **AND** invalid records are rejected by validation before identity classification

### Requirement: Traceable outcomes and processing statistics
Silver SHALL publish source ingestion ID, verified SHA-256, declared format, and rules version with the result. It SHALL identify each outcome by a one-based logical source record ordinal and retain rejected record data with structured reasons. A completed result SHALL account for each source record exactly once as accepted, duplicate, or rejected.

#### Scenario: Account for and trace every source record
- **WHEN** a result is retrieved for an ingestion with accepted, duplicate, and rejected records
- **THEN** the result exposes total, accepted, duplicate, and rejected counts whose outcome counts sum to the total
- **AND** each source ordinal occurs in exactly one outcome, and each rejected record includes its source data and stable reason codes

#### Scenario: Keep logical source positions stable
- **WHEN** a CSV record spans quoted physical lines or a JSON element has nested values
- **THEN** the record is counted once and its ordinal identifies its position after the CSV header or within the JSON array

### Requirement: Idempotent publication and retry
Silver SHALL publish at most one complete result for a Bronze ingestion ID and rules version. An identical verified retry SHALL return that result without replacing it. Cancellation or an unexpected failure before publication SHALL leave no new visible result and permit retry.

#### Scenario: Replay a completed run after restart
- **GIVEN** processing has published a completed result or a document-level rejection
- **WHEN** the host restarts and the same verified source and rules version are submitted
- **THEN** the response points to the original result, with unchanged counts, record decisions, and source references

#### Scenario: Resolve concurrent requests
- **WHEN** concurrent requests process the same verified source and rules version
- **THEN** a single complete result becomes visible, and every successful caller obtains the same result

#### Scenario: Recover from cancellation or a failed write
- **WHEN** processing is canceled or storage fails before publication
- **THEN** no partial result is retrievable and a later admissible request can publish under the same processing identity
- **AND** client aborts and unexpected faults follow the existing diagnostics contracts

### Requirement: Safe and bounded local processing API
Silver SHALL expose its processing and retrieval routes only in Development to direct loopback clients. It SHALL validate identifiers before storage access, enforce processing size and record limits, and exclude payloads, rejected values, identifiers from invoice records, credentials, and physical storage paths from diagnostics.

#### Scenario: Trigger and retrieve processing by stable resource
- **WHEN** a local Development caller sends a bodyless `POST /api/silver/ingestions/{ingestionId}/processing/v1`
- **THEN** the first completed publication returns HTTP 201 and a matching replay returns HTTP 200, with a compact summary and a result Location
- **AND** `GET` at that Location returns HTTP 200 with the full published result or HTTP 404 if no result exists

#### Scenario: Reject unexpected clients and invalid identifiers
- **WHEN** a caller uses a route outside Development, a non-loopback peer, an unsupported rules version, or a malformed ingestion ID
- **THEN** Silver returns HTTP 404 for inaccessible routes or unsupported versions and HTTP 400 for a malformed ID reaching the endpoint, without Bronze or Silver storage access

#### Scenario: Bound processing work
- **WHEN** the source exceeds the configured byte or record limit
- **THEN** processing returns HTTP 413, publishes no result, and permits a retry under a configuration that admits the source

#### Scenario: Protect processing diagnostics and files
- **WHEN** processing reports outcomes or rejects unsafe filesystem targets
- **THEN** diagnostics omit original filenames, source payloads, rejected values, credentials, raw query strings, and storage paths
- **AND** filesystem access is confined to the configured private roots and does not follow managed-path links
