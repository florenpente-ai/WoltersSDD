# Proposal

## Why

FiscalDataPlatform needs a durable copy of each submitted synthetic invoice file so later stages can trace their inputs and reprocess the same bytes. Bronze ingestion establishes that entry point and preserves the evidence needed to investigate future validation and deduplication decisions.

## What Changes

- Accept one synthetic invoice file per upload, classify CSV and JSON by the supplied filename extension, and preserve the original bytes, including malformed content and duplicate or invalid business records.
- Assign an ingestion ID and associate the original filename, UTC ingestion timestamp, declared format, byte count, and SHA-256 checksum with it. Retrieve the metadata and exact file bytes by that ID.
- Apply configurable upload limits and safe filename and identifier handling. Use an import key to make retries safe while retaining separate submissions of identical files.
- Provide local Development HTTP endpoints backed by asynchronous filesystem storage. Publish metadata and content together so failed or canceled uploads cannot expose a partial ingestion.

## Capabilities

### New Capabilities

- `bronze-invoice-ingestion` covers file admission, byte preservation, traceability, retrieval, retry semantics, and fault behavior.

### Modified Capabilities

## Impact

- Add ingestion and retrieval use cases and a storage port to Application, a local filesystem adapter to Infrastructure, and HTTP endpoints to the existing API. Keep the approved dependency graph. Extend the existing xUnit suites and document the local workflow.
- Exclude invoice parsing and business validation, Silver transformations, Gold aggregations, Angular, Azure resource provisioning, and Azure Data Factory implementation. The metadata lives with the raw file and requires no EF Core or database.
- Local development requires no Azure account or cloud spend. A later ADLS Gen2 adapter can implement the same contract after cloud-specific publication, failure recovery, authorization, and cost are verified.
- Review the proposed upload contract, default size limit, retry identity, and local-only exposure before implementation.
