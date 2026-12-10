# Proposal

## Why

The educational MVP currently requires command-line requests to upload invoices, execute the local pipeline, and inspect Gold results. A small Angular dashboard will let users follow a synthetic upload from Bronze to a fiscal report and see how document rejection, activity failure, and replay affect the outcome.

## What Changes

- Add a local single-page dashboard for raw CSV and JSON uploads, ingestion metadata, and selection of uploads from the current page session.
- Run the existing Bronze-to-Gold pipeline and display ordered Silver and Gold outcomes, including business status, recognized failures, publication or replay, and request identifiers for diagnostics.
- Retrieve the committed Gold snapshot and show per-currency totals, fiscal breakdowns, and quality metrics.
- Document and verify the same browser workflow with the default filesystem provider and local Azurite. Use the existing Development API through an Angular loopback proxy.

## Capabilities

### New Capabilities

- `angular-dashboard` covers the local browser workflow from upload through snapshot review.

### Modified Capabilities

## Impact

- Adds an Angular workspace under `src/FiscalDataPlatform.Dashboard/` and local README instructions after approval. Review the Angular 21 LTS toolchain choice and the in-memory session scope.
- Consumes the existing Bronze upload, local pipeline, and Gold snapshot read contracts. The scope requires no API additions or canonical spec changes.
- Runs locally with synthetic data. Azurite is optional for everyday use and part of local provider verification. Cloud services, authentication, deployment, and infrastructure provisioning are out of scope, with no cloud costs.
- Fiscal processing stays in .NET. The dashboard uses Angular's built-in UI and HTTP features without SSR, microfrontends, a state-management framework, or a component framework.
