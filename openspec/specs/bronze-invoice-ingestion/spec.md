# bronze-invoice-ingestion Specification

## Purpose

Preserve synthetic invoice source files and their provenance so later processing can retrieve and replay the exact input.

## Requirements

### Requirement: Declared-format file admission
The Bronze API SHALL accept one raw `application/octet-stream` body per `POST /api/bronze/ingestions`. It SHALL decode the UTF-8 percent-encoded `X-Invoice-Filename` value, classify the declared format by its case-insensitive final extension, and admit only CSV and JSON. It SHALL preserve the bytes without inspecting document syntax, invoice schemas, or records.

#### Scenario: Preserve CSV and JSON bytes
- **WHEN** a caller uploads a synthetic file named `invoices.CSV` or `invoices.json` with valid upload headers
- **THEN** the API returns HTTP 201 with the ingestion metadata and a Location header pointing to its metadata route
- **AND** the stored bytes match the request body byte for byte, including any byte order mark, line endings, and trailing whitespace

#### Scenario: Preserve duplicate and invalid records
- **WHEN** an admitted file contains repeated invoices, invalid invoice values, malformed document syntax, or zero bytes
- **THEN** Bronze preserves the entire input under one ingestion ID

#### Scenario: Reject unsupported declared formats and encodings
- **WHEN** the filename has an unsupported or missing extension, the media type is unsupported, or the request declares a non-identity content coding
- **THEN** the API returns HTTP 415 and publishes no ingestion

### Requirement: Bounded upload size
The Bronze API SHALL enforce a configurable positive maximum in bytes per upload. An upload at the limit is admissible, and a request exceeding it SHALL publish no ingestion, including when its length is unknown before reading.

#### Scenario: Accept the exact limit
- **GIVEN** a configured limit of 1024 bytes
- **WHEN** a caller uploads an otherwise admissible file of exactly 1024 bytes
- **THEN** the upload succeeds and records 1024 as its size

#### Scenario: Reject an oversized body
- **GIVEN** a configured limit of 1024 bytes and an unused import key
- **WHEN** the declared length exceeds 1024 bytes or an upload without a declared length crosses that limit
- **THEN** the API returns HTTP 413 and neither metadata nor content becomes retrievable

### Requirement: Traceable and retrievable ingestions
Bronze SHALL assign each accepted submission a unique ingestion ID and record the original filename, UTC ingestion timestamp, declared format, byte count, and SHA-256 checksum. Both `GET /api/bronze/ingestions/{ingestionId}` and `GET /api/bronze/ingestions/{ingestionId}/content` SHALL remain available for that ID after restart.

#### Scenario: Retrieve metadata and exact content
- **WHEN** a caller uploads a synthetic file and uses the returned ID after the API restarts
- **THEN** the metadata endpoint returns HTTP 200 with all required fields and the same ID and timestamp returned at upload
- **AND** the raw endpoint returns HTTP 200 with a binary attachment whose bytes, size, and SHA-256 match the original file and metadata

#### Scenario: Retrieve an unknown ingestion
- **WHEN** a caller requests metadata or content for a well-formed ID with no committed ingestion
- **THEN** the requested route returns HTTP 404

### Requirement: Safe and repeatable submissions
Bronze SHALL require a UUID v4 in the `Idempotency-Key` header for each upload. A replay with the same key, original filename, and bytes SHALL return the original ingestion and timestamp. A different file or filename with that key SHALL be rejected. Identical files submitted with different keys SHALL have separate ingestion IDs.

#### Scenario: Recover after a lost response
- **GIVEN** an upload committed successfully and the client did not receive the response
- **WHEN** the client retries with the same key, filename, and bytes
- **THEN** the API returns HTTP 200 with the original metadata and no new ingestion

#### Scenario: Preserve separate identical submissions
- **WHEN** a caller uploads identical bytes under the same filename using two different import keys
- **THEN** both uploads return HTTP 201 with different ingestion IDs and the same content checksum

#### Scenario: Resolve concurrent requests for the same key
- **WHEN** two otherwise admissible requests with the same key race to publish
- **THEN** one returns HTTP 201, and the other returns HTTP 200 for matching inputs or HTTP 409 for conflicting inputs
- **AND** the committed bytes and metadata remain those of the winning request

#### Scenario: Reject a conflicting replay
- **GIVEN** a committed ingestion for an import key
- **WHEN** a caller reuses the key with a different filename or payload
- **THEN** the API returns HTTP 409 and the original metadata and bytes remain retrievable unchanged

### Requirement: Safe local access
The Bronze API SHALL expose its routes only in Development to direct loopback clients. It SHALL reject unsafe filename and identifier inputs, prevent storage access through filesystem links or outside the configured root, and exclude payloads, original filenames, import keys, credentials, and storage paths from ingestion diagnostics.

#### Scenario: Reject unsafe identifiers and filenames
- **WHEN** an upload presents invalid, missing, or repeated filename or key fields, or an ingestion route receives a malformed ID
- **THEN** the request is rejected before resolving a storage location, with HTTP 400 when it reaches the endpoint
- **AND** path separators, rooted forms, and control characters in a decoded filename are rejected

#### Scenario: Deny an unsafe filesystem target
- **GIVEN** a link or reparse point in a managed storage path
- **WHEN** an upload or retrieval would traverse that path
- **THEN** the operation fails without following the link or revealing its target

#### Scenario: Limit route exposure
- **WHEN** a caller requests a Bronze route outside Development or through a non-loopback connection
- **THEN** the route returns HTTP 404 and the request performs no Bronze storage I/O

#### Scenario: Protect diagnostic data
- **WHEN** success, conflict, rejection, cancellation, or storage failure is recorded for an ingestion request
- **THEN** diagnostics omit the original filename, body, import key, credentials, and physical storage paths

### Requirement: Complete publication and safe failure
Bronze SHALL make content and metadata visible together after successful publication. I/O failure or cancellation before publication SHALL leave no visible entry from the failed attempt and permit retry. Unexpected storage failures before response headers SHALL return sanitized HTTP 500. Client aborts SHALL follow the existing cancellation contract.

#### Scenario: Retry after a failed write
- **GIVEN** an unused import key
- **WHEN** content, metadata, or publication fails before commit
- **THEN** neither artifact is retrievable, the response exposes no internal storage detail, and a subsequent admissible retry can commit under the same key

#### Scenario: Cancel during upload
- **GIVEN** an unused import key
- **WHEN** a client aborts while the body is being streamed and before publication
- **THEN** active I/O observes cancellation, no partial ingestion is retrievable, and a later admissible retry can commit

#### Scenario: Handle an incomplete committed entry
- **GIVEN** a committed entry is missing its metadata or payload
- **WHEN** a caller requests either representation
- **THEN** Bronze reports a sanitized storage failure without exposing partial data or treating the entry as an unknown ingestion
