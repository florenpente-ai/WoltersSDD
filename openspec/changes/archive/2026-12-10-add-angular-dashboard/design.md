# Design

## Context

The .NET 10 API already accepts Bronze uploads, executes the pipeline synchronously, and exposes immutable Gold snapshots. The [Bronze](../../specs/bronze-invoice-ingestion/spec.md), [pipeline](../../specs/local-pipeline-orchestration/spec.md), [Gold](../../specs/gold-invoice-aggregations/spec.md), and [API diagnostics](../../specs/api-diagnostics/spec.md) specs define the boundary. The README documents port 5080, synthetic fixtures, and the optional local Azurite provider.

## Goals / Non-Goals

**Goals.** Keep one standalone browser screen, a typed HTTP boundary, and reproducible local verification against the actual API.

**Non-goals.** Cross-session ingestion discovery, execution history, live progress, and raw invoice or row-level lineage views are outside the dashboard scope.

## Decisions

### Toolchain and structure

Use the latest stable Angular **21.x** release and matching CLI available at implementation, with a reproducible npm lockfile. The installed Node.js **24.12.0** and npm **11.6.2** support this choice. Angular 21 accepts Node `^20.19.0 || ^22.12.0 || ^24.0.0`, TypeScript `>=5.9.0 <6.0.0`, and RxJS 7 within `^7.4.0`. Angular 21 is in LTS. The active Angular 22 series requires Node 24.15.0 or newer on the 24.x line. Choosing Angular 21 keeps the installed runtime usable. [Angular version compatibility](https://angular.dev/reference/versions) · [Angular release support](https://angular.dev/reference/releases)

Use standalone components, strict TypeScript and template checks, native HTML controls, CSS, and built-in Angular facilities. The root component coordinates the workflow. Focused components render upload and selection controls, ordered activities, and the Gold views. Angular DI provides one `DashboardApiService` for the HTTP boundary. Use CLI Vitest and Angular's HTTP testing utilities. [Angular 21 CLI defaults](https://v21.angular.dev/cli/generate/application)

```text
src/FiscalDataPlatform.Dashboard/
  angular.json
  package.json
  package-lock.json
  src/
    proxy.conf.json
    app/
      app.*                       dashboard shell and workflow state
      api/                        DashboardApiService, DTOs, safe error mapping
      upload/                     file form and session ingestion selection
      pipeline/                   execution summary and activity results
      gold/                       snapshot summary, fiscal tables, and quality
```

Keep tests next to their service or component. Use one dashboard page with an upload/selection area, an activity list, and a Gold summary. Native labeled controls and semantic tables support keyboard use. Status announcements use live regions, outcomes have text labels, and wide breakdown tables can scroll within their region on narrow screens.

### Local connectivity

Serve Angular on loopback at port 4200. Open `http://localhost:4200`, configuring the listener for localhost only. Use the Angular CLI development server proxy with `/api/**` as the match and `http://127.0.0.1:5080` as the target, preserving the path. Explicit IPv4 for the upstream avoids localhost resolution differences. Launch the API in `Development` on that loopback address. The API checks the actual TCP peer and maps the routes only in Development. The Angular proxy must stay loopback-bound because another client reaching the proxy could otherwise appear local to the API. Browser requests use relative URLs. No global CORS configuration, credentials, or provider flags are needed. [Angular CLI proxy configuration](https://angular.dev/tools/cli/serve)

### Wire contracts

| Existing route | Dashboard contract |
| --- | --- |
| `POST /api/bronze/ingestions` | Send the selected `File` directly as a binary body with `Content-Type: application/octet-stream`, percent-encoded `X-Invoice-Filename`, and UUID v4 `Idempotency-Key`. Read HTTP 201 for new publication or 200 for replay. Both return `ingestionId`, `originalFileName`, `ingestedAtUtc`, `format`, `sizeBytes`, and `sha256`. |
| `POST /api/pipelines/bronze-silver-gold` | Send JSON containing only `ingestionIds`, with exactly that casing and 1–100 unique IDs in selection order. The API bounds the body to 16 KiB. Read `correlationId`, overall `status`, ordered `activities`, and optional `goldReference`. HTTP 200 covers completed and failed executions. |
| `GET /api/gold/snapshots/v1/{snapshotId}` | Retrieve the committed summary with `snapshotId`, `goldRulesVersion`, `silverRulesVersion`, and `sourceCount`. Use the version and snapshot ID from the successful `goldReference`, under the known v1 API route. |
| `GET /api/gold/snapshots/v1/{snapshotId}/aggregates` | Read `snapshotId`, `totalsByCurrency`, `byCustomer`, `byMonth`, `byVatRate`, and `byCustomerMonthVatRate`. Rows carry `currency`, `invoiceCount`, and decimal strings `netAmount`, `vatAmount`, and `grossAmount`. Applicable dimensions are `customerId`, `month`, and `vatRate` (decimal string or null). |
| `GET /api/gold/snapshots/v1/{snapshotId}/quality` | Read `snapshotId` and `quality`. Show `sources` (selected, completed, document rejected), `silverRows` (total, accepted, duplicates, rejected), `rowRejectionReasons` and `documentRejectionReasons` (code and count), and `goldDecisions` (included, duplicates, conflict candidates, conflicting identities). |

Use browser `crypto.randomUUID()` on the trustworthy localhost origin. Generate a key once when creating an upload attempt. Hold the original `File`, encoded filename, and key in memory across an uncertain response so an explicit Retry sends the same request. Encode any characters outside the URI unreserved set, including the characters left unescaped by `encodeURIComponent` such as parentheses. Replacing the file or choosing a new upload creates a distinct attempt. Never silently rotate a key after a network error, HTTP 500, or 409. Validate the final extension case-insensitively and let the API enforce admissibility and its configurable size limit. Bronze accepts file bytes independently of syntax and does not require the browser MIME type to match the invoice format.

Each activity exposes `name`, `type`, and `status` with values `completed`, `failed`, or `blocked`. Read optional `ingestionId`, `silverResultReference` (`ingestionId` and `rulesVersion`), `silverBusinessStatus`, `failureCode`, and `publicationDisposition`. Show Silver `document_rejected` alongside completed execution. Display `published` or `replayed` exactly as reported for completed activities. Map `bronze_ingestion_not_found`, `bronze_integrity_mismatch`, `silver_limit_exceeded`, `silver_result_not_found`, and `gold_limit_exceeded` to short local explanations. Use a generic safe message for unfamiliar failure codes.

Map HTTP status and operation to local wording. Cover invalid requests (400), unavailable routes or missing snapshots (404), conflicting upload keys (409), request or selection limits (413), unsupported uploads (415), and unexpected failures (500). Handle connection loss, proxy errors and non-JSON responses with fixed fallback wording. Show a bounded plain-text `traceId` when available from Problem Details and optional known `activityType` on a pipeline 500. Use `correlationId` for a returned execution summary. Never display raw error bodies, arbitrary titles or details, or log request bodies, keys, or metadata. No extra client telemetry is required.

### Session state and reads

Use signals for the in-memory ingestion list keyed by ID, pending upload attempt, ordered selection, execution result, and Gold view. Use computed signals for action eligibility and separate request state for upload, pipeline, and Gold reads. RxJS handles HTTP composition and finalization; tie subscriptions to the component lifetime. Disable pending actions and guard their handlers synchronously. Capture a stable selection for the request with selection controls frozen during the run. There is one in-flight request per upload and pipeline operation, and one in-flight batch of Gold reads. Keep the Run action disabled through the automatic Gold read so a newer run cannot race its result.

When a run starts, clear the previous execution and Gold view. Keep the newly returned execution visible during snapshot loading and on read failure. After successful Gold, fetch all three views in parallel and present them together after their IDs match the active snapshot. If a read fails or identifiers are inconsistent, retain the successful execution and offer a retry of the reads only. An HTTP 200 failed execution with blocked or failed Gold never triggers reads. Offer deliberate reruns with the same selection to use the backend replay contract.

Show money as the server's fixed-scale decimal strings with an explicit currency column or heading. Keep every breakdown row attached to its currency and treat `month` as a calendar label. Render null VAT rate as “Undefined” and a defined zero rate as “0.00%.” Gold already performs reconciliation, aggregation, and rate bucketing. The browser only presents the returned rows and quality counts.

## Risks / Trade-offs

- **Existing contract coverage.** The current routes cover the requested workflow. Bronze has per-ID reads but no collection listing. The synchronous pipeline has no persisted execution history or progress API, and Gold reads are by snapshot ID. Session-only selection, a pending indicator followed by final activity results, and reads via `goldReference` fit these boundaries. Refreshing the page clears the session and its retry key. Existing committed artifacts remain in the configured provider.
- **Configurable storage limits.** Bronze and Silver limits can differ by launch configuration. Bronze acceptance can be followed by a recognized Silver limit failure. Use the API outcomes to explain which stage failed.
- **Bounded but potentially large Gold views.** Start with a snapshot summary and currency totals, with the larger breakdown tables available on demand in the page. Retrieve the existing complete read views and avoid extra fiscal computation or API pagination.
- **Provider portability.** The filesystem launch needs only .NET in addition to the frontend tooling. Azurite requires Docker and local storage and exercises the same UI and API routes. Hosted Azure, cloud setup, and cloud verification are outside this change.

## Migration Plan

Add the workspace alongside the backend after approval and document the local start and verification commands. Existing artifacts and API clients require no migration. The dashboard can be stopped independently of the API and its stored data.
