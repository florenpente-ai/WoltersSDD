# Proposal

## Why

The fiscal pipeline currently runs against a local filesystem. A Blob Storage provider exercised against Azurite will let contributors verify object-storage behavior for Bronze, Silver, and Gold on a local machine before proposing a cloud deployment.

## What Changes

- Add an opt-in Blob provider using the official `Azure.Storage.Blobs` SDK and a private container for each layer. Keep the local filesystem provider as the default.
- Select one provider for all three layers through configuration. Reuse the existing application storage contracts and preserve current API responses, identifiers, fiscal rules, and processing limits.
- Use conditional creation to publish complete objects without replacing committed data. Preserve checksums, lineage, idempotent retries, isolation between concurrent writers, and sanitized failures.
- Provide Docker Compose configuration with persistent Azurite storage, an opt-in integration suite, and documentation for setup, verification, and service differences.

## Capabilities

### New Capabilities

- `blob-storage-provider` defines provider selection, persistent local Blob storage, and the publication, integrity, privacy, and recovery guarantees the Blob provider must preserve.

### Modified Capabilities

## Impact

- Adds an Infrastructure SDK dependency and provider wiring at the API composition root. The Bronze, Silver, Gold, and diagnostics specifications remain the baseline behavior for both providers.
- Review the single-object publication design, the emulator-only connection, and the opt-in Docker test workflow. Each provider has its own dataset. Switching providers does not copy data or fall back to another store.
- Local acceptance uses synthetic data and requires Docker for the Azurite suite. An Azure subscription, cloud credentials, and cloud resources are unnecessary. Azure or ADLS Gen2 deployment, migration, Azure Data Factory integration, and cloud acceptance are outside this change. A later cloud change would need its own approval and review of identity, storage, transactions, and transfer costs.
