# Tasks

## 1. Committed input contract and snapshot identity

- [x] 1.1 Define the application command and outcome contract for local HTTP and future job adapters. Add xUnit tests for canonical snapshot IDs, manifest order independence, changes in scope and version, and rejection of empty, invalid, repeated, or unsupported inputs. (G1, G6, G7, G8)
- [x] 1.2 Implement the version-aware, read-only Silver adapter and provenance projection. Add xUnit integration tests with two committed version files for the same ingestion, staged or absent inputs, malformed or inconsistent results, oversized reads, unsafe paths, and cancellation. Verify that only the requested version is opened and existing Bronze and Silver artifacts remain byte-for-byte unchanged. (G1, G6, G7)

## 2. Reconciliation, fiscal views, and quality

- [x] 2.1 Implement deterministic cross-ingestion identity reconciliation and private decision lineage. Add xUnit tests for equivalent copies in either order, case and customer differences, conflict groups containing repeated variants, each normalized field that can cause a conflict, and separate Silver rejection handling. Assert representative and conflict references. (G2, G6)
- [x] 2.2 Implement currency totals and the customer, month, effective VAT and combined breakdowns. Add xUnit tests for exact decimal arithmetic, currency separation, calendar boundaries, empty views, exact midpoint rounding, grouping by the final two-decimal effective rate in both rate-bearing views, zero VAT, zero net with or without VAT, and reconciliation of every breakdown to its currency total. (G3, G4)
- [x] 2.3 Implement and test aggregate quality counters and reason summaries. Assert conservation of selected results, Silver row counts and Gold decisions, including document rejections without row counts, multi-reason rows, and distinct conflicting-identity and conflict-candidate counts. (G2, G5)

## 3. Local snapshot storage and retry

- [x] 3.1 Implement deterministic JSON storage under a private Gold root and reuse the atomic no-overwrite publication mechanism. Add xUnit storage tests for separate roots, link rejection, staged-file invisibility, byte-for-byte deterministic rebuild, persisted provenance, and read-after-restart. Run existing Bronze and Silver storage tests as regression coverage. (G1, G6, G7)
- [x] 3.2 Implement bounded, cancellable orchestration of the Gold use case and verify the winning result on replay or contention. Add xUnit integration tests for independent-process contention with concurrent readers, cancellation before commit, failed publication, retry after a lost response, fingerprint mismatch, and excessive total rows. Assert that an earlier valid snapshot remains readable after an incompatible replay. (G1, G6, G7)

## 4. Local API and dashboard contract

- [x] 4.1 Add the generation, summary, aggregates, and quality endpoints with Development OpenAPI. Add xUnit API tests for HTTP 201 and 200 with a stable Location, matching snapshot IDs across GETs, amount strings and null VAT rate, HTTP 400, 404, and 413, and Development or direct-loopback access checks that verify denied calls perform no storage I/O. (G3, G4, G7, G8)
- [x] 4.2 Add privacy-safe processing signals and use the existing exception and cancellation contracts. Add xUnit tests for sanitized and correlated HTTP 500 responses, no unexpected error on client abort, and omission of recognizable synthetic sensitive values from responses, logs, traces, and metric tags as applicable. (G7, G8)
- [x] 4.3 Document local Gold configuration, manifest submission, response schema, replay, and safe storage operations in the README. Verify the documented requests on a temporary local store and verify that the application command can be called without ASP.NET Core or a cloud SDK. (G1, G6, G7, G8)

## 5. End-to-end verification

- [x] 5.1 Add an xUnit end-to-end test that imports both repository fixtures and a synthetic malformed document through Bronze, commits their Silver results, and generates Gold. Assert the exact EUR totals, bucket and customer breakdowns, stage counts and document reason, private lineage to Bronze checksums and Silver ordinals, unchanged upstream bytes, and replay with permuted inputs after restart. (G1–G8)
- [x] 5.2 Run the Release restore, build, and full test suite from the README and rerun `openspec validate add-gold-aggregations --strict`. Record scenario-to-test evidence, local filesystem and platform coverage, and any unverified checks. Confirm the existing project dependency test still passes. (G1–G8)

## 6. Independent verification follow-up

- [x] 6.1 Reuse Silver v1 checks for persisted CSV headers and format-specific document rejection reasons. Verify sanitized errors and no snapshot for both inconsistent inputs. (G1, G5, G8)
- [x] 6.2 Enforce the API request limit for chunked JSON and plain text and verify cancellation during staging, cleanup, and retry. (G7)
- [x] 6.3 Repeat the Release build, full suite, and strict validation. Attempt multiprocess publication on Linux with Docker and record verified platforms and limitations. (G1–G8)
- [x] 6.4 Run `PublicationProcessTests` on a private Linux filesystem and verify atomic publication under independent processes. (G7)

## Verification evidence

| Requirement | Automated evidence |
| --- | --- |
| G1 | `GoldSilverSourceTests` checks exact committed version selection, absent and staged files, corrupted results, and managed links. The `GoldApiTests` fixture workflow verifies that Bronze and both Silver version files remain unchanged. |
| G2 | `GoldProcessorTests` covers equivalent, case-distinct, and conflicting candidates with deterministic references and separate Silver rejections. |
| G3–G4 | `GoldProcessorTests` checks calendar periods, currencies, exact decimal totals, empty views, effective-rate grouping and rounding, and reconciliation of every breakdown. `GoldApiTests` verifies fixture totals, two-decimal wire values, and the undefined rate. |
| G5 | `GoldProcessorTests`, `GoldSilverSourceTests`, and the `GoldApiTests` fixture workflow cover quality conservation, repeated reason codes, document rejection, and conflicting candidates. |
| G6 | `GoldManifestTests`, `LocalGoldStoreTests`, and the `GoldApiTests` fixture workflow verify manifest identity, deterministic rebuild, source fingerprints and decision lineage, replay after restart, and refusal to overwrite on changed input. |
| G7 | `PublicationProcessTests` races independent hosts and reads. `LocalGoldStoreTests` and `GoldApiTests` cover staging and failed publication, client abort, and recovery. Manifest, API, Silver reader, and processor tests cover the four limits. |
| G8 | `GoldApiTests` verifies statuses, response schemas and OpenAPI discovery, loopback and environment restrictions, and privacy in Problem Details, logs, traces, and metric tags. `ProjectDependencyTests` verifies the project boundaries. |

The initial implementation verification also exercised the README workflow against a real loopback Development host with temporary stores.

### Independent verification follow-up on 2026-12-06

- G1, G5, and G8. `GoldApiTests.Inconsistent_persisted_Silver_results_return_sanitized_errors_without_publication` covers an invalid completed CSV header, a CSV-only rejection reason on JSON, and a JSON-only reason on CSV. Each case returns a correlated, sanitized HTTP 500, leaves Silver bytes intact, and returns 404 for the uncommitted snapshot.
- G7. `GoldApiTests.Oversized_chunked_requests_return_413_before_reading_Silver` sends 16,385 bytes over HTTP/1.1 to Kestrel using both `application/json` and `text/plain`. Both return HTTP 413 before storage reads or publication.
- G7. `LocalGoldStoreTests.Cancellation_while_writing_staging_leaves_no_visible_snapshot_and_allows_retry` cancels a paused writer after it has written partial bytes to the temporary file. It verifies invisibility during staging, cleanup after cancellation, and a successful retry. `Two_staged_writers_return_the_same_committed_snapshot` synchronizes two store instances before publication and verifies one winner and one replay.
- The full Release rebuild on Windows passed with zero warnings and errors. The full xUnit suite passed with 67 unit tests and 84 integration tests, with zero failures or skips. The suite includes `PublicationProcessTests` for Gold and the Bronze and Silver regressions. Strict OpenSpec validation passed for the change and all active specs.
- After Docker Desktop started, the Release Linux run passed all seven tests in `PublicationProcessTests` and `LocalGoldStoreTests` using `mcr.microsoft.com/dotnet/sdk:10.0.401`. The repository was mounted read-only and the build and test stores used the container's local filesystem. Independent processes published exactly one committed result for Bronze, Silver, and Gold. Gold readers observed only absence or a complete snapshot. The Gold store tests also verified cancellation, staging cleanup, retry, and deterministic two-writer contention.

## Workflow follow-up

- Sync and archive only after verifying the approved scenarios and recording the evidence.
- Azure-specific publication guarantees, retries, identity, cancellation, and cost checks belong to a separate approved cloud change. The local acceptance suite requires no Azure resources.
