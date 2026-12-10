# Tasks

## 1. Emulator and test setup

- [x] 1.1 Add the official `Azure.Storage.Blobs` package to Infrastructure through central package management. Pin the SDK and a compatible service API version and official Azurite image. Add Compose for the Blob service with a loopback-only port, private persistent named volume, access/debug logs disabled, and emulator telemetry disabled. Verify that `docker compose config` resolves the pinned image and volume and that the SDK can reach the running emulator using the development account. (B4, B5)
- [x] 1.2 Add opt-in xUnit Azurite test setup with isolated containers and an emulator availability check. Document how to start Compose, run the tests, preserve or explicitly remove the volume, and distinguish Azurite, Azure Blob Storage, and ADLS Gen2. Verify that the default test run works with Docker stopped and that opting in fails when Azurite is unavailable. (B4, B5)

## 2. Provider selection and shared publication behavior

- [x] 2.1 Bind `Storage:Provider` at the composition root and wire all four storage ports together for the selected provider. Validate distinct container names, reject unsupported remote or cloud settings, and document the provider switch and independent datasets. Test invalid configurations and values, the filesystem default with existing data, and sanitized failures with Azurite unavailable and no filesystem fallback. (B1, B4)
- [x] 2.2 Initialize private containers idempotently after request validation and implement a shared conditional Blob upload within Infrastructure. Verify that the pinned SDK isolates block IDs by attempt and passes the create-only condition and metadata to both Put Blob and Put Block List. Against Azurite, test contention with different bytes, no visibility before a block commit, conditional collision handling, cancellation before commit, and unrelated storage errors that must not return a replay. (B1, B2, B4)

## 3. Bronze, Silver, and Gold adapters

- [x] 3.1 Implement the Bronze Blob adapter using the existing streaming write callback, private staging, and one conditional publication for raw bytes and metadata. Verify exact bytes and SHA-256, zero-length input, filename metadata at the supported Unicode length boundary, both declared and streamed oversize rejection, matching and conflicting replays, distinct import keys, missing or malformed metadata, and cleanup and retry after staging failure. Document the staging cleanup procedure. (B2, B3, B4)
- [x] 3.2 Implement both Silver ports with the existing result format and shared validation and projection. Verify result and document-rejection replay, exact Gold source version selection, bounded reads, inconsistent or absent committed input, and that a same-length Bronze corruption returns the existing integrity response even after a prior successful run. (B2, B3)
- [x] 3.3 Implement the Gold Blob adapter with the existing JSON contract and manifest and fingerprint reconciliation. Verify read after restart, replay after committed Silver bytes change, preservation of earlier Gold bytes, and source lineage and quality against the persisted Silver results. (B2, B3)
- [x] 3.4 Verify Development and direct-loopback access restrictions, invalid input before provision or storage access, and rejection of anonymously readable configured containers. Exercise storage failures and request cancellation and check correlated errors, application and SDK logs, activities, metric tags, and Azurite logging for synthetic secrets, payloads, and identifiers. (B1, B4)

## 4. End-to-end acceptance

- [x] 4.1 Against Azurite, run the existing fixtures from Bronze through Gold and assert the contracted totals, provenance, and quality. Recreate the emulator with the same Compose volume and use fresh hosts to retrieve and replay all three layers. Verify that switching back to the filesystem exposes its original dataset. (B1, B3, B5)
- [x] 4.2 Run independent loopback hosts against shared test containers. Race matching and conflicting Bronze submissions and equivalent Silver and Gold requests while reading concurrently. Verify one publication per identity, complete-or-absent reads, and recovery through a separate host after pre-commit cancellation or failure and after an acknowledged service commit whose application response is lost. (B2, B4)
- [x] 4.3 Run the full Release build, the Docker-free regression suite and dependency checks, the opted-in Azurite suite and Compose recreation check, and `openspec validate add-azure-storage-provider --strict`. Record tool versions, scenario evidence, and any unverified checks. (B1–B5)

## Verification evidence

- B1. The filesystem default passed the existing regression suite. The Azurite fixture workflow switched to Blob storage and back to the original filesystem dataset. A separate two-host check with Azurite stopped returned a correlated, sanitized HTTP 500 for an ingestion still readable from the filesystem host with HTTP 200.
- B2. Independent loopback processes raced through each layer. The block-transfer test staged both Bronze candidates before allowing a commit. Captured requests had disjoint block IDs, a conditional block-list commit, and one complete winning payload and metadata pair. Separate-host retries recovered from cancellation, an injected failed commit, and a lost acknowledgment after commit.
- B3. Verified original Bronze bytes and SHA-256, Bronze upload limits and metadata, Silver result limits and version selection, and unchanged Gold snapshots on incompatible replay. The fixture run produced two EUR invoices with 150.00 net, 31.50 VAT, and 181.50 gross and verified source fingerprints, lineage, and quality.
- B4. Verified denied requests before container provisioning, rejection of public containers, anonymous access denial, correlated error responses, SDK cancellation, and omission of synthetic private values in application and SDK diagnostics. Compose logs contained only generic emulator startup messages.
- B5. On Windows with .NET SDK 10.0.401, Docker Compose 5.7.0, Azure.Storage.Blobs 12.30.2 with service API 2025-11-05, and Azurite 3.37.0, the full Release build passed with zero warnings and errors. The test run without Azurite passed 155 tests and skipped the nine emulator cases. One explicitly enabled case failed as expected while Azurite was stopped. With both Azurite flags enabled, all 164 tests passed, including 97 integration tests and 67 unit tests. The persistence test confirmed a new container ID after recreation and retrieved and replayed all three layers from the retained volume. Strict OpenSpec validation passed. Azure and ADLS Gen2 cloud behavior were outside local acceptance.

## Workflow follow-up

- Verify the approved scenarios before synchronizing the specification and archiving the change.
- Azure and ADLS Gen2 deployment and verification require a separate approved scope, identity and access decisions, and explicit authorization for resources and costs.
