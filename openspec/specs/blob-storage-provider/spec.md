# blob-storage-provider Specification

## Purpose

Run the fiscal data pipeline against private Blob containers in a local Azurite emulator while preserving its existing storage and processing guarantees.

## Requirements

### Requirement: B1 Consistent storage provider selection
The application SHALL select one provider for Bronze, Silver, and Gold through configuration. The filesystem SHALL remain the default and keep its existing configuration and stored data readable. Azurite SHALL use three distinct private containers. An invalid provider or invalid Azurite settings SHALL fail with a sanitized configuration error. A storage failure SHALL NOT trigger fallback to another provider.

#### Scenario: Run the existing filesystem workflow
- **WHEN** a contributor runs the application with existing filesystem settings and no provider override
- **THEN** existing data remains readable and the Bronze, Silver, and Gold workflows run without Docker or Blob configuration

#### Scenario: Select a separate Blob dataset
- **GIVEN** separate filesystem and Azurite datasets
- **WHEN** a contributor selects Azurite and runs the same API workflow
- **THEN** each layer reads and writes its configured container and existing filesystem data stays unchanged
- **AND** switching back makes the filesystem dataset available again

#### Scenario: Reject invalid or unavailable storage
- **WHEN** configuration specifies an unknown provider, invalid or duplicate container names, or an endpoint outside the supported local emulator configuration
- **THEN** startup rejects that configuration without echoing connection details
- **WHEN** the selected emulator is unreachable or an existing container allows anonymous access
- **THEN** operations on the affected container fail safely without reading or writing through the filesystem provider

### Requirement: B2 Atomic and repeatable Blob publication
For each logical identity, the Blob provider SHALL publish at most one complete object using a conditional write that prevents overwrites. Bronze content and metadata, each Silver result, and each Gold snapshot SHALL each become visible together as a complete record. A concurrent caller or retry SHALL resolve the committed winner under the existing layer contracts.

#### Scenario: Resolve competing Bronze submissions
- **WHEN** independent hosts race with the same import key and matching or conflicting synthetic inputs
- **THEN** exactly one creates the ingestion and subsequent responses are HTTP 200 for matching inputs or HTTP 409 for conflicting inputs
- **AND** the winner's metadata and payload remain paired and unchanged, and different import keys can publish identical bytes independently

#### Scenario: Resolve competing Silver and Gold requests
- **WHEN** independent hosts race to process the same ingestion and Silver rules version or the same Gold manifest
- **THEN** exactly one publication wins for each identity, matching callers obtain the same committed result, and concurrent readers see either absence or complete data
- **AND** in-progress data cannot be retrieved as a committed Bronze ingestion, Silver result, or Gold snapshot

#### Scenario: Recover from failure, cancellation, or a lost response
- **WHEN** a request is canceled or storage fails before the publication boundary
- **THEN** no partial result is retrievable and a later admissible attempt can publish under the same identity
- **WHEN** a conditional commit succeeds but the response is lost or the caller disconnects
- **THEN** a retry through another host returns the original committed result without replacing it

### Requirement: B3 Storage integrity and fiscal parity
The Blob provider SHALL preserve original Bronze bytes, metadata, size, and SHA-256, and apply the existing Silver and Gold validation, bounds, version selection, and lineage contracts. An invalid or incomplete committed object SHALL fail through the existing layer error contract. A changed input under an existing Gold identity SHALL NOT replace the stored snapshot.

#### Scenario: Process both fixtures with the selected provider
- **WHEN** the repository CSV and JSON fixtures are uploaded to Azurite, processed in Silver, and selected for Gold
- **THEN** the original bytes and SHA-256 are preserved, Silver reports two accepted, one duplicate, and two rejected rows per ingestion, and Gold reports two EUR invoices with 150.00 net, 31.50 VAT, and 181.50 gross
- **AND** quality figures, source versions, fingerprints, and lineage agree with the committed source artifacts

#### Scenario: Distinguish missing data from inconsistent data
- **WHEN** a valid identity has no committed object
- **THEN** the API returns the existing not-found outcome
- **WHEN** an existing Bronze blob has missing or invalid metadata, a readable Bronze payload has a same-length checksum mismatch during Silver processing, or Gold reads an inconsistent selected Silver result
- **THEN** the existing sanitized error or integrity response is returned, and no new downstream result is published

#### Scenario: Refuse incompatible Gold replay
- **GIVEN** a committed Gold snapshot
- **WHEN** a selected Silver result at the same identity and version has changed bytes
- **THEN** regeneration fails under the existing fingerprint contract and the earlier snapshot remains available unchanged

### Requirement: B4 Private local Blob access and diagnostics
The Azurite workflow SHALL require only local synthetic data and SHALL preserve the Development and direct-loopback API restrictions. Container and object addressing SHALL use configured container names and validated application identifiers. Public access SHALL be disabled, and diagnostics SHALL exclude connection details, secrets, object URLs and names, source data, and private business identifiers.

#### Scenario: Deny external or invalid requests without storage access
- **WHEN** a caller uses a storage route outside Development, from a non-loopback peer, or with an invalid identifier or filename
- **THEN** the existing route or validation response is returned before any storage access, including container provisioning
- **AND** a valid configured container cannot be read anonymously

#### Scenario: Sanitize Blob failures and preserve cancellation
- **WHEN** the emulator returns an unexpected failure before API response headers or a client aborts an in-flight storage request
- **THEN** failures use the existing correlated sanitized response and cancellation propagates without an unexpected-error event for the abort
- **AND** application and emulator diagnostics expose no credentials, payloads, private identifiers, or storage locators

### Requirement: B5 Persistent and reproducible emulator workflow
The repository SHALL provide a documented Docker Compose workflow that persists Azurite data across container recreation. An explicit integration test run SHALL exercise the real emulator and fail if it is unavailable. The default Release test workflow SHALL remain usable without Docker or Azure credentials.

#### Scenario: Recreate the emulator with retained data
- **WHEN** a contributor follows the documented Compose workflow, writes artifacts to all three containers, and recreates the emulator while retaining its volume
- **THEN** the artifacts and their identifiers remain readable and repeat submissions return the existing committed results

#### Scenario: Run acceptance locally
- **WHEN** a contributor runs the documented opt-in Azurite tests
- **THEN** they exercise the named local emulator and cover publication, recovery, integrity, privacy, and fiscal parity
- **AND** the documentation explains what Azurite verifies and which Azure Blob Storage and ADLS Gen2 guarantees require separate cloud verification
