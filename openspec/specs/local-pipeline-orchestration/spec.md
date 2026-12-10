# local-pipeline-orchestration Specification

## Purpose

Run the existing Bronze, Silver, and Gold processing operations as one explicit local pipeline whose inputs, execution order, dependencies, outcomes, and final result can be reviewed and retried safely.

## Requirements

### Requirement: Explicit pipeline inputs
The pipeline SHALL accept a JSON object with the sole case-sensitive property `ingestionIds`, a nonempty ordered list of unique syntactically valid Bronze ingestion IDs bounded by the existing Gold source limit, and use the supported Silver and Gold rules versions.

#### Scenario: Reject invalid pipeline selection
- **WHEN** a request has missing, null, empty, duplicate, or malformed IDs, malformed JSON, or unknown JSON properties including alternate casing of `ingestionIds`
- **THEN** the API returns sanitized HTTP 400 without starting any processing activity
- **WHEN** the request body exceeds 16 KiB or the selection exceeds 100 IDs
- **THEN** the API returns sanitized HTTP 413 without starting any processing activity

#### Scenario: Preserve the requested activity order
- **GIVEN** a valid list of two committed Bronze ingestion IDs in a specified order
- **WHEN** the pipeline executes
- **THEN** it reports one Silver activity per ID in that order and passes those selected IDs to the existing Gold operation

### Requirement: Fixed ordered activities and dependencies
The pipeline SHALL execute one Silver processing activity per selected ingestion in order, followed by one Gold activity that depends on successful completion of every Silver activity.

#### Scenario: Execute all stages successfully
- **GIVEN** two selected Bronze ingestions that can be processed by Silver
- **WHEN** the pipeline runs
- **THEN** it reuses existing Silver processing for each ID, invokes Gold once with the corresponding Silver selections, and returns the final Gold snapshot ID and rules versions

#### Scenario: Continue independent Silver activities after a recognized failure
- **GIVEN** a selected ingestion returns a recognized Silver processing failure
- **WHEN** the pipeline continues its sequential activity list
- **THEN** each remaining independent Silver activity is attempted and the dependent Gold activity is blocked

#### Scenario: Completed document rejection remains aggregatable
- **GIVEN** Silver commits a `document_rejected` result for a selected ingestion
- **WHEN** the pipeline runs
- **THEN** that activity has execution status `completed`, its Silver business result status is `document_rejected`, and Gold receives the selected ingestion for existing quality accounting

#### Scenario: Recognized Gold result failure is reported
- **GIVEN** all Silver activities complete but Gold returns a missing selected Silver result or its aggregate row limit outcome
- **WHEN** the pipeline finishes
- **THEN** Gold has execution status `failed`, the execution status is `failed`, and the response has no Gold reference

### Requirement: Explicit activity response contract
Each activity SHALL return `name`, `type`, and `status`; Silver activities SHALL also return their `ingestionId`, an optional committed Silver reference, and its business status when available. A failure code SHALL appear only for a failed activity.

Completed Silver and Gold activities SHALL report `publicationDisposition` as `published` or `replayed` according to the existing processor outcome. The response SHALL omit this field for failed and blocked activities.

#### Scenario: Return a completed Silver activity
- **GIVEN** Silver returns a committed result with business status `completed` or `document_rejected`
- **WHEN** its activity is reported
- **THEN** `name` is `silver:<ingestionId>`, `type` is `silver`, `status` is `completed`, and the result reference contains only the ingestion ID and rules version while `silverBusinessStatus` carries the Silver result status

#### Scenario: Return failed and blocked activities
- **GIVEN** a recognized Silver processing failure prevents Gold from running
- **WHEN** the execution summary is returned
- **THEN** the failed Silver activity has `type` `silver`, its ingestion ID, and a stable `failureCode`; the Gold activity has `type` `gold`, `status` `blocked`, and no failure code

#### Scenario: Report overall execution status and correlation
- **WHEN** the request completes with activity results
- **THEN** the summary contains a nonempty request `correlationId`, overall `status` equal to `completed` only when Gold completes and `failed` when any activity fails, ordered activities, and a Gold reference only when Gold completes

### Requirement: Known activity failures and HTTP behavior
Only the existing typed Silver and Gold processing outcomes SHALL become failed activities in an HTTP 200 execution summary; syntactically valid but unavailable IDs SHALL use the missing-source outcome. Validation failures SHALL use HTTP 400 or 413, while unexpected exceptions SHALL propagate to sanitized HTTP 500 handling.

#### Scenario: Report recognized Bronze source absence
- **GIVEN** a syntactically valid ingestion ID has no committed Bronze content
- **WHEN** Silver returns its `SourceNotFound` outcome
- **THEN** that activity fails with code `bronze_ingestion_not_found`, the overall execution is `failed`, Gold is blocked, and the API returns HTTP 200 with the execution summary

#### Scenario: Report recognized Silver integrity or size outcomes
- **GIVEN** Silver returns `IntegrityMismatch` or `TooLarge`
- **WHEN** the pipeline reports the activity
- **THEN** its failure code is respectively `bronze_integrity_mismatch` or `silver_limit_exceeded`, and the API returns HTTP 200 with the failed execution summary

#### Scenario: Report recognized Gold outcomes
- **GIVEN** Gold returns `SourceNotFound` or `LimitExceeded`
- **WHEN** the pipeline reports the Gold activity
- **THEN** its failure code is respectively `silver_result_not_found` or `gold_limit_exceeded`, and the API returns HTTP 200 with no Gold reference

#### Scenario: Distinguish storage outage from missing source
- **GIVEN** a store reports an absent committed source using the existing null/typed outcome contract
- **WHEN** the pipeline processes that ID
- **THEN** it reports the corresponding missing-source activity code
- **WHEN** storage I/O fails or committed storage data is incomplete or corrupt and an operation throws
- **THEN** the exception is not converted into an activity result and the API returns sanitized HTTP 500 Problem Details with a nonempty trace ID

### Requirement: Safe replay without pipeline history
The pipeline SHALL persist no execution history and SHALL rely on the existing immutable, idempotent Silver and Gold operations when the same selection is submitted again.

#### Scenario: Replay a completed pipeline request
- **GIVEN** the same selected Bronze IDs are submitted after a successful execution
- **WHEN** the pipeline runs again
- **THEN** existing Silver and Gold operations return their committed results, the Gold snapshot ID is unchanged, and each completed activity reports `publicationDisposition` as `replayed` without replacement artifacts

#### Scenario: Replay after partial Silver progress
- **GIVEN** a multi-ingestion execution committed some Silver results before a later Silver activity returned a recognized failure
- **WHEN** the same selection is submitted again after the missing or failing source becomes processable
- **THEN** prior Silver results report `replayed`, newly committed Silver results report `published`, no Silver result is republished or replaced, and Gold runs only after every Silver activity completes

#### Scenario: Replay after Gold failure before publication
- **GIVEN** all Silver activities completed and Gold returned a recognized failure or threw before publishing a snapshot
- **WHEN** the same selection is submitted again and its inputs are available
- **THEN** committed Silver results are reused and Gold safely retries publication without replacing any committed artifact

#### Scenario: Replay after Gold publication and lost response
- **GIVEN** Gold publication committed but the response was lost or an unexpected exception occurred before the caller received it
- **WHEN** the same canonical selection is submitted again
- **THEN** committed Silver results are reused and Gold resolves the existing snapshot with the same snapshot ID without overwrite or duplicate publication

### Requirement: Unexpected exception context and diagnostics
Unexpected processor or orchestration exceptions SHALL remain HTTP 500 failures, use the existing sanitized Problem Details and structured error logging conventions, and carry only safe activity context in addition to the request trace identifier.

#### Scenario: Preserve safe activity context on unexpected failure
- **GIVEN** a Silver or Gold processor throws an unexpected infrastructure or application exception
- **WHEN** the exception reaches API error handling
- **THEN** the failure is not returned as HTTP 200, one structured error event records the request trace ID and bounded activity type (`silver` or `gold`), and the Problem Details response includes the trace ID and may include that activity type
- **AND** neither response nor logs expose exception messages, exception type names, ingestion IDs, invoice data, credentials, connection strings, or storage paths

#### Scenario: Propagate cancellation
- **GIVEN** an activity is waiting on asynchronous storage work
- **WHEN** the client cancels the request
- **THEN** cancellation is propagated, subsequent activities do not run, and the abort is not converted into an unexpected HTTP 500 error event

### Requirement: Local API access and diagnostics
The pipeline API SHALL be available only in Development to direct loopback clients, validate its bounded JSON request before storage access, and exclude source IDs and invoice data from execution telemetry.

#### Scenario: Refuse remote or non-Development access
- **WHEN** a caller invokes the pipeline outside Development or through a non-loopback connection
- **THEN** the API returns HTTP 404 and performs no pipeline storage I/O

#### Scenario: Correlate successful execution diagnostics
- **WHEN** a pipeline execution completes with an activity summary
- **THEN** the summary and structured execution log share a nonempty request correlation ID, and logs and metric dimensions contain no ingestion IDs, invoice data, credentials, or storage paths

### Requirement: Provider compatibility
The pipeline SHALL use the already selected Bronze, Silver, and Gold providers without provider-specific orchestration behavior or fallback.

#### Scenario: Run and replay with the filesystem provider
- **GIVEN** the default filesystem provider and committed Bronze inputs
- **WHEN** the pipeline executes and is retried after partial progress or Gold publication failure
- **THEN** existing filesystem contracts provide the same activity outcomes, reuse committed results, and resolve at most one final Gold snapshot

#### Scenario: Run and replay with the opt-in Azure Blob provider
- **GIVEN** the configured Azure Blob provider is available through the existing local emulator setup
- **WHEN** the pipeline executes and is retried after partial progress or Gold publication failure
- **THEN** conditional Blob publication provides the same activity outcomes and replay behavior without filesystem fallback
