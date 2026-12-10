# Tasks

## 1. Application orchestration

- [x] 1.1 Add the fixed pipeline request, execution/activity response contracts, stable typed-outcome code mapping, and sequential Application orchestrator; verify order, every response field/value, `document_rejected` completion, recognized failures, independent Silver continuation, and Gold blocking with deterministic unit tests (Requirements: Fixed ordered activities and dependencies; Explicit activity response contract; Known activity failures and HTTP behavior).
- [x] 1.2 Add the safe activity-context exception wrapper without swallowing unexpected exceptions or request cancellation; verify unexpected Silver and Gold exceptions propagate with only the fixed activity type attached and cancellation is unchanged (Requirement: Unexpected exception context and diagnostics).
- [x] 1.3 Verify replay after partial Silver progress: an initial committed result is returned as `Replayed`, unresolved inputs are processed on the next request, Gold waits for all Silver successes, and no committed Silver result is republished (Requirement: Safe replay without pipeline history).
- [x] 1.4 Verify Gold recovery with deterministic stores for failure before publication and for commit followed by a lost/failed response; assert Silver results are reused and the same canonical Gold ID resolves without replacement or overwrite (Requirement: Safe replay without pipeline history).

## 2. Local API adapter and errors

- [x] 2.1 Register the orchestrator and add `POST /api/pipelines/bronze-silver-gold` with Development/loopback access, case-sensitive bounded JSON parsing, pre-I/O validation, and OpenAPI response contracts including publication disposition. Verify the generated OpenAPI operation and API integration tests (Requirements: Explicit pipeline inputs, Explicit activity response contract, Local API access and diagnostics).
- [x] 2.2 Verify missing, null, empty, malformed, duplicate, unavailable, oversized, and unknown-property inputs including alternate casing of `ingestionIds`. Assert 400/413 validation responses, HTTP 200 known activity-failure summaries with each stable code, and no storage calls for invalid requests (Requirements: Explicit pipeline inputs, Known activity failures and HTTP behavior).
- [x] 2.3 Inject store I/O failures and unexpected processor exceptions; verify HTTP 500 sanitized Problem Details with trace ID and bounded activity type, one structured error event with the same correlation and activity context, and no exception text, IDs, payloads, credentials, connection strings, or paths in response/logs (Requirement: Unexpected exception context and diagnostics).
- [x] 2.4 Verify non-Development and remote denial, request cancellation, ordinary summary/log correlation, and absence of source IDs or invoice data in telemetry with integration tests (Requirements: Local API access and diagnostics; Unexpected exception context and diagnostics).

## 3. Provider integration

- [x] 3.1 Exercise a successful multi-ingestion pipeline and replay after partial Silver progress against temporary filesystem roots; assert previously committed Silver results are reused and each resulting Gold snapshot is readable once all Silver activities complete (Requirements: Safe replay without pipeline history; Provider compatibility).
- [x] 3.2 Exercise Gold failure before publication and committed publication with a lost response against filesystem storage; verify replay reuses Silver and returns or publishes exactly one unchanged canonical Gold snapshot (Requirements: Safe replay without pipeline history; Provider compatibility).
- [x] 3.3 Extend the existing explicitly opted-in Azurite integration suite to verify partial progress and replay after both Gold failure before publication and Gold commit with a lost response. Verify conditional Blob publication without filesystem fallback. Live Azure/ADLS Gen2 verification is out of scope (Requirements: Safe replay without pipeline history, Provider compatibility).

## 4. Integrated verification

- [x] 4.1 Run the solution's unit and default integration suites plus strict OpenSpec validation; verify local scenarios pass without Docker/Azure and report any environment-limited Azurite checks separately (Requirements: all).
