# Angular Dashboard Spec Delta

## Purpose

Let users follow synthetic invoice imports through the local Bronze-to-Gold pipeline and review the published fiscal and quality results in a browser.

## ADDED Requirements

### Requirement: D1 Bronze file submission and retry

The dashboard SHALL submit one CSV or JSON file at a time through the raw Bronze upload contract. Each new submission SHALL use a UUID v4 import key. An explicit retry of the same submission SHALL reuse its key, filename, and bytes.

#### Scenario: Upload CSV and JSON with their original bytes

- **WHEN** a user submits a synthetic CSV or JSON file, including a filename with spaces or non-ASCII characters
- **THEN** the request sends the original bytes with `Content-Type: application/octet-stream`, a UTF-8 percent-encoded `X-Invoice-Filename`, and an `Idempotency-Key`
- **AND** the dashboard shows the returned ingestion ID, original filename, timestamp, format, size, and SHA-256 after HTTP 201 or replay HTTP 200

#### Scenario: Recover from an uncertain upload response

- **GIVEN** a Bronze upload committed but its response was lost
- **WHEN** the user retries the same attempt from the current page
- **THEN** the original request is resubmitted with its original key and the dashboard lists the returned ingestion only once
- **AND** deliberately starting a new upload uses a new key even when the file is identical

#### Scenario: Handle rejected uploads

- **WHEN** the user selects an unsupported extension or the API rejects the upload with HTTP 400, 409, 413, or 415
- **THEN** the dashboard reports an actionable error and adds no successful ingestion entry for that attempt

### Requirement: D2 Selection and pipeline execution

The dashboard SHALL let users select successful ingestions from the current page session and start the existing local pipeline with one to 100 unique IDs. It SHALL show pending state and prevent duplicate submissions while each operation is pending.

#### Scenario: Submit the selected ingestion IDs in order

- **WHEN** the user runs the pipeline with a valid selection
- **THEN** the dashboard sends JSON with only the case-sensitive `ingestionIds` property, in selection order
- **AND** the Run action is disabled for an empty selection and a selection cannot exceed 100 IDs

#### Scenario: Suppress duplicate pending actions

- **WHEN** the user repeats an upload, pipeline run, or Gold read retry action while that operation is pending
- **THEN** the dashboard exposes the pending state and issues only one request for the action
- **AND** eligible actions become available again when the operation settles

### Requirement: D3 Pipeline outcomes and replay

The dashboard SHALL display the overall execution status and ordered Silver and Gold activities from the execution summary. It SHALL distinguish activity status, Silver business status, and publication disposition.

#### Scenario: Show publication and replay for the same selection

- **WHEN** a new selection completes and the user deliberately runs the same selection again
- **THEN** each activity shows its returned `published` or `replayed` disposition and the dashboard shows the same Gold snapshot ID for the replay
- **AND** the dashboard shows the execution correlation ID

#### Scenario: Show a committed document rejection

- **WHEN** Silver reports activity status `completed` and business status `document_rejected`
- **THEN** the dashboard shows the document rejection and renders the associated Gold snapshot when Gold completes

#### Scenario: Show recognized activity failures in an HTTP 200 summary

- **WHEN** the pipeline reports overall failure with a recognized Silver or Gold failure code
- **THEN** the dashboard shows the failed activity with a safe explanation, shows blocked Gold when present, and requests no Gold snapshot for that execution
- **AND** failed and blocked activities display no publication disposition

### Requirement: D4 Safe HTTP and connection errors

The dashboard SHALL present concise, operation-specific error messages for failed HTTP requests and lost connections. It SHALL render the API trace ID when available and keep raw error bodies out of the UI and client logs.

#### Scenario: Present a sanitized API or proxy error

- **WHEN** the API returns HTTP 400, 404, 409, 413, 415, or 500, or the connection fails or yields a non-JSON proxy error
- **THEN** the dashboard displays safe local wording based on the operation and status, with the API's trace ID when present
- **AND** it exposes no raw payload, exception details, credentials, or storage diagnostics and clears the pending state

### Requirement: D5 Gold snapshot and fiscal results

The dashboard SHALL retrieve the committed snapshot for a successful execution and render fiscal and quality views tied to that snapshot ID. It SHALL preserve the API's decimal values and keep monetary results separate by currency.

#### Scenario: Render fiscal and quality views for one snapshot

- **WHEN** Gold snapshot reads succeed
- **THEN** the dashboard shows the snapshot identity and rules versions, totals by currency, breakdowns by customer, issue month, effective VAT and their combined grain, plus source, Silver row, rejection reason and Gold decision metrics
- **AND** a snapshot with no eligible invoices shows an empty fiscal state and still shows its quality metrics

#### Scenario: Keep currencies and VAT buckets distinct

- **GIVEN** a snapshot contains EUR and USD rows and both a zero and an undefined effective VAT rate
- **WHEN** the dashboard renders the snapshot
- **THEN** every monetary row identifies its currency, the dashboard produces no cross-currency total, and the undefined VAT bucket is distinguishable from `0.00%`

#### Scenario: Recover from a failed Gold read

- **WHEN** an aggregate, quality, or summary read fails after Gold completes
- **THEN** the dashboard retains the execution outcome and snapshot reference and lets the user retry reading that same snapshot without starting another pipeline run
- **AND** the dashboard never presents data from another execution as part of this snapshot

### Requirement: D6 Local and accessible dashboard

The dashboard SHALL run on localhost and reach the Development API using same-origin relative requests forwarded by the loopback development proxy. It SHALL support both local storage providers with the same browser behavior and offer keyboard-operable controls and readable feedback at narrow widths.

#### Scenario: Run the same browser workflow with both providers

- **GIVEN** the API is configured for the filesystem or local Azurite
- **WHEN** the user opens the dashboard locally, uploads fixtures, and runs and replays the pipeline
- **THEN** both runs use the same browser routes and controls, through the local proxy, without provider settings or credentials in the client

#### Scenario: Use the dashboard with a keyboard and narrow viewport

- **WHEN** a user selects files and ingestions, runs the pipeline, and reviews the results using the keyboard at a narrow viewport
- **THEN** inputs and controls have accessible names and visible focus, pending and error messages are announced, and fiscal tables remain readable and navigable
