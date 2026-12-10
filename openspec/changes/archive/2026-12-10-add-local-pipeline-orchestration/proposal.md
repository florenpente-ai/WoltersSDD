# Proposal

## Why

Developers can invoke Silver and Gold independently, but must currently coordinate their order and inputs themselves. A local orchestration endpoint will demonstrate an Azure Data Factory style pipeline while reusing the existing, deterministic business operations and provider selection.

## What Changes

- Add one fixed Bronze-to-Silver-to-Gold pipeline that accepts an explicit, ordered list of committed Bronze ingestion IDs.
- Process each selected ingestion sequentially in Silver, then aggregate in Gold only after every Silver activity completes successfully.
- Return a correlated execution summary with explicit activity fields, publication disposition for completed Silver and Gold activities, Silver business result status, stable codes for recognized processing failures, and the final Gold snapshot reference.
- Return known typed processing failures in an HTTP 200 failed-execution summary; preserve sanitized HTTP 500 Problem Details and error logging for unexpected exceptions.
- Expose the operation as a Development-only, loopback-only API endpoint, consistent with the existing processing routes.
- Rely on existing Silver and Gold idempotency for whole-request replay after partial progress or Gold publication failure; do not add internal retries or execution persistence.

## Capabilities

### New Capabilities

- `local-pipeline-orchestration`: Execute the fixed local pipeline with explicit inputs, dependencies, activity outcomes, and a final Gold reference.

### Modified Capabilities

None. This introduces a separate use case and endpoint; existing Bronze, Silver, Gold, diagnostics, and storage requirements remain unchanged.

## Impact

- Application: a pipeline request, execution result, and one explicit orchestration service that composes the existing Silver and Gold processors; unexpected processor exceptions retain safe activity context while propagating to API error handling.
- API: one Development loopback POST endpoint, bounded request validation, and safe context in sanitized unexpected-error diagnostics.
- Infrastructure and dependencies: no changes expected. Existing filesystem remains default and selected Azure Blob/Azurite stores are reused through the current composition root.
- Verification: Application unit tests and API integration tests with filesystem stores, plus opt-in Azurite compatibility coverage using existing provider test conventions. No cloud resources or costs are required.
