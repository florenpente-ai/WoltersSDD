# Proposal

## Why

Silver validates invoices and resolves identities within each ingestion. The dashboard needs reproducible fiscal totals across ingestions, with explicit reconciliation and quality statistics that explain what contributed to those totals.

## What Changes

- Generate immutable Gold snapshots from an explicit set of committed ingestions processed under one selected Silver rules version.
- Reconcile Silver-accepted invoices across ingestions. Count equivalent copies once and exclude groups with conflicting accepted values from financial totals.
- Publish invoice counts and decimal net, VAT, and gross totals by currency, with breakdowns by customer, issue month, and effective VAT rate.
- Publish quality statistics and preserve source-level and decision-level lineage. Expose snapshot generation and dashboard reads through the local REST API.
- Define a replayable application command for future orchestration. Initial execution and verification use local JSON and synthetic data.

## Capabilities

### New Capabilities

- `gold-invoice-aggregations` covers Gold source selection, reconciliation, fiscal totals, quality statistics, lineage, and the snapshot API.

### Modified Capabilities

## Impact

- Adds a Gold application use case, local storage adapters, API endpoints, and xUnit coverage. Existing Bronze and Silver files and public contracts remain compatible.
- Review the explicit reporting scope, conflict exclusion, currency separation, and effective VAT buckets derived from Silver amounts. The current Silver contract provides no declared VAT rate or tax-line breakdown.
- Angular UI, currency conversion, correction workflows, and Azure deployment are outside this change. Local runs have no cloud dependencies or service charges. A future Azure deployment would need separate verification of publication and retries, with orchestration, compute, and storage costs reviewed before provisioning.
