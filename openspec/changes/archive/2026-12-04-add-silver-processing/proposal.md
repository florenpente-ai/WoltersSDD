# Proposal

## Why

Bronze preserves synthetic invoice files, including malformed and inconsistent records. Silver will produce traceable, validated invoice data and explain why records were excluded, so later consumers can use the data and reproduce the decisions.

## What Changes

- Process one committed Bronze ingestion at a time. Verify its SHA-256 before parsing and leave the Bronze payload and metadata immutable.
- Parse the repository's synthetic CSV and JSON formats into a common invoice model. Validate required fields, calendar dates, currencies, and monetary totals using exact decimal arithmetic.
- Within each ingestion, retain one representative of exact normalized duplicates and report all conflicting records for the same invoice identity as rejected. Retain rejected records and stable reasons with a reference to their Bronze ingestion and source position.
- Recover valid records when their boundaries remain known. Publish a document-level rejection when the parser cannot trust those boundaries.
- Publish one deterministic result per ingestion and rules version. Provide a Development loopback API to trigger processing, return a compact summary with counts, and retrieve the result.

## Capabilities

### New Capabilities

- `silver-invoice-processing` covers verified input, parsing, invoice validation, per-ingestion deduplication, rejection evidence, repeatable publication, and local API access.

### Modified Capabilities

## Impact

- Use the existing Application Bronze reader, add processing and a Silver storage port under the approved project graph, and implement local JSON storage in Infrastructure. Extend the existing xUnit suites and local documentation.
- Use a versioned processing contract for future Azure Data Factory orchestration. Local builds and tests require no Azure resources or spending. Future deployment must verify storage publication semantics, secured invocation, and operational cost separately.
- Exclude cross-ingestion reconciliation, Gold aggregation, Azure provisioning, Angular, and production tax compliance. Review the proposed identity scope, monetary limits, and whole-document rejection policy before implementation.
