# Design

## Context

See [proposal.md](proposal.md) for motivation and [the capability delta](specs/local-pipeline-orchestration/spec.md) for externally visible behavior. Silver and Gold processors are registered in the Development API composition root. Their result contracts distinguish recognized outcomes from thrown exceptions. Missing stores/results return `null` and become `SourceNotFound`; Silver also returns `IntegrityMismatch` and `TooLarge`, while Gold returns `SourceNotFound` and `LimitExceeded`. Store I/O failures, inconsistent committed data, and unexpected application failures throw. The existing exception handler returns sanitized HTTP 500 Problem Details with a trace ID and one structured error event.

## Goals / Non-Goals

**Goals:**

- Compose the existing Application operations behind one explicit pipeline boundary.
- Preserve per-ingestion order, independent Silver progress, Gold dependencies, and safe replay.
- Keep public activity results bounded and separate activity execution status from Silver business status.
- Preserve existing server error behavior for exceptions while adding only safe activity context.

**Non-Goals:**

- A general graph engine, configurable activity definitions, or custom retry framework.
- Durable execution history, asynchronous execution, scheduling, or cloud orchestration.
- Changes to fiscal rules, storage formats, provider selection, or existing Silver and Gold contracts.

## Decisions

### Compose existing processors in one Application service

Add one `PipelineOrchestrator` that receives the existing `SilverProcessor` and `GoldProcessor`. Its fixed request and result records define one ordered Silver activity per ID, one dependent Gold activity, and the response fields in the capability spec. Do not add a generic activity interface, graph representation, DI abstraction for one implementation, storage port, queue, or persistence model.

Execute Silver sequentially in the caller's order. For recognized typed failures, record that activity as failed and continue remaining independent Silver activities; Gold is blocked if any Silver activity failed. A committed Silver result with business status `document_rejected` is a completed activity and is passed to Gold. Invoke Gold once only after all Silver activities have a committed result, using `GoldManifest.Create` and its v1 rules. Gold may sort IDs canonically for snapshot identity while the response preserves request activity order.

### Separate recognized outcomes from exceptions

Only typed processor outcomes become HTTP 200 execution summaries with overall status `failed`. Map `SilverOutcome.SourceNotFound` to `bronze_ingestion_not_found`, `SilverOutcome.IntegrityMismatch` to `bronze_integrity_mismatch`, and `SilverOutcome.TooLarge` to `silver_limit_exceeded`. Map `GoldOutcome.SourceNotFound` to `silver_result_not_found` and `GoldOutcome.LimitExceeded` to `gold_limit_exceeded`. These codes describe stable public conditions, not CLR exception types. Published and replayed Silver outcomes with either `completed` or `document_rejected` business status count as completed activities.

The stores return null only for an absent committed Bronze or Silver object; the processors convert that to their typed `SourceNotFound` outcomes. Store outages, inaccessible storage, incomplete committed records, corrupt data, identity mismatches thrown by Gold, and other unexpected Application failures throw. Do not catch those as activity-result failures or continue the pipeline. Wrap a thrown exception only in a small Application `PipelineActivityException` carrying the fixed activity type (`silver` or `gold`) and original inner exception, then propagate it. This preserves activity context without converting the failure into a successful HTTP response. Request cancellation propagates unchanged.

At the API exception boundary, recognize the wrapper only to add its bounded activity type to the existing single structured error event and Problem Details extensions alongside the request trace ID. Continue to omit exception text, exception type, ingestion ID, payload, credentials, connection strings, and storage paths. Non-wrapped failures outside an activity continue through the existing generic sanitized 500 handling. This is a narrow enrichment of the current traceId convention, not a second logging path.

### Keep the API adapter thin and local

Map `POST /api/pipelines/bronze-silver-gold` only with the Development endpoints and apply the existing direct-loopback guard. Accept a strict JSON object containing only the case-sensitive property `ingestionIds`. Use the existing 16 KiB request bound and 100-source maximum, with unique syntactic ID validation before invoking the Application service. Missing, null, empty, malformed, or duplicate IDs and malformed/unknown-property JSON return sanitized HTTP 400. Exceeding either bound returns HTTP 413. Rules versions are fixed to supported v1 values.

A syntactically valid but absent Bronze ID is not a request-validation error: Silver returns `SourceNotFound`, and the API returns HTTP 200 with a failed activity summary and `bronze_ingestion_not_found`. A genuinely unavailable store throws and returns HTTP 500. Recognized Gold outcomes also return HTTP 200 with their mapped activity code. Any unexpected exception returns HTTP 500 Problem Details, never a pipeline summary. A failed Gold activity has no Gold reference; an unexpected Gold exception uses the Problem Details error response. Include the same request trace ID used by Problem Details as `correlationId` in ordinary execution summaries.

Each activity exposes `name`, `type`, and `status` (`completed`, `failed`, or `blocked`). Silver `name` is `silver:<ingestionId>` and Gold `name` is `gold`; `type` is `silver` or `gold`. Silver activities carry `ingestionId`; committed results add a minimal reference of ingestion ID and rules version plus `silverBusinessStatus` (`completed` or `document_rejected`). A `failureCode` appears only for `failed` activities. Blocked Gold has no failure code. Do not return raw `SilverResult` evidence or storage paths. The final Gold reference is the existing `GoldSummary`.

### Rely on idempotent publication for request replay

Completed Silver and Gold activities include `publicationDisposition` with the stable value `published` or `replayed`, mapped directly from the processor outcome. This field is separate from execution status and Silver business status. The API omits it for failed or blocked activities.

Do not retry activities internally. Silver verifies the current Bronze bytes before reading and returning an existing result, then publishes at most one immutable result per ingestion and rules version. Thus a replay after partial progress reuses earlier results as `Replayed`; an input without a result is processed and published once it is available. If Bronze changed, Silver returns its existing integrity failure rather than reusing a result against changed evidence.

Gold uses a canonical manifest-derived snapshot ID and reads the selected committed Silver sources on each call. If Gold fails before publication, a later request reuses Silver results and can publish the snapshot. If publication committed but the response was lost, Gold’s read/conditional-publication path validates and returns the existing snapshot with the same ID. Local Gold uses atomic no-overwrite publication; Blob uses conditional creation and reads the winner. Neither path overwrites a committed snapshot. Gold must still be able to read all selected Silver sources on replay; an unavailable source remains a recognized missing-source outcome or a 500 if its store throws.

### Verify locally and across selected providers

Use deterministic test doubles for Application order, failure, and replay tests without timing thresholds. API integration tests use temporary filesystem roots and verify request bounds, typed summary status, unexpected 500 behavior, safe activity context, trace correlation, and single error logging. Test partial-progress recovery and Gold failure both before publication and after committed publication/lost response. Extend the explicit Azurite opt-in suite for equivalent provider behavior. No live Azure behavior is claimed; Azure identity, networking, service transaction semantics, and costs need separate approved verification.

## Risks / Trade-offs

- **A recognized failed Silver input still allows later independent Silver activities to run** → report all independent outcomes and block only dependent Gold work.
- **A pipeline has no durable run record** → deterministic Silver and Gold references provide replay evidence; history is outside this MVP.
- **Sequential Silver processing increases latency** → keep memory and execution order bounded; defer parallelism until throughput needs are demonstrated.
- **The API exception boundary needs a small safe activity context envelope** → carry only `silver` or `gold`; retain generic sanitized handling for failures outside processor calls.
- **Azurite cannot prove managed Azure or ADLS Gen2 behavior** → use only local emulator compatibility and obtain approval before cloud verification that incurs cost.

## Migration Plan

No persisted schema or configuration migration is required. Existing filesystem users gain the Development endpoint with no provider changes. Existing Azure Blob/Azurite configuration continues to select all existing stores. Rollback consists of removing the endpoint and Application orchestration service; Bronze, Silver, and Gold artifacts remain valid and unchanged.
