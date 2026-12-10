# Design

## Context

The local Bronze store publishes a directory containing a payload and a metadata sidecar. Silver and Gold publish one JSON document per identity and rules version. The local adapters use filesystem-specific operations and validate committed data when they read it. The API currently registers the local stores directly, including the Silver reader used by Gold. See [the proposal](proposal.md) and [the Blob provider delta](specs/blob-storage-provider/spec.md).

## Goals / Non-Goals

**Goals**

- Exercise real Blob requests through the same Bronze, Silver, and Gold use cases and REST routes.
- Keep each logical publication independently atomic and test the behavior across application processes.
- Make the ordinary filesystem workflow and the opt-in Azurite workflow reproducible from the same solution.

**Non-goals**

- Cloud provisioning, identity integration, ADLS Gen2 filesystem APIs, Azure Data Factory, and cross-provider migration.
- Dual writes, data synchronization, a provider plug-in framework, or a new fiscal rules version.

## Decisions

### Select storage at the composition root

Bind a single `Storage:Provider` setting with `FileSystem` as the default and `AzureBlob` as the opt-in value. Select all four existing application ports together: `IBronzeStore`, `ISilverResultStore`, `IGoldSilverSource`, and `IGoldSnapshotStore`. Both Silver ports share the selected Silver adapter. Retain the current per-layer filesystem paths, limits, and endpoint access rules. Keep the official SDK package in Infrastructure under central package management. The API composition root wires the adapters and the core keeps its existing dependencies.

Use the SDK development-storage connection (`UseDevelopmentStorage=true`) internally. It uses Azurite's public emulator account and the local Blob endpoint on port 10000. No supplied key, token, or real account connection string is needed. The supported settings under `Storage:AzureBlob` are the three container names, defaulting to `bronze`, `silver`, and `gold`. Validate names and distinctness before storage operations. Reject attempts to configure a remote endpoint or real account under this provider. Configure the provider only for the existing Development routes. Invalid configuration errors identify the setting without printing supplied values.

Create missing containers idempotently as private on first eligible use. Verify that a pre-existing container is private before use and fail safely if it permits anonymous access. Keep the emulator account dedicated to local synthetic development and its access settings under operator control. Container creation and lookups stay behind endpoint access and request validation. There is no filesystem fallback if Azurite fails.

### Use one committed blob per publication

| Layer | Key in its container | Committed representation |
| --- | --- | --- |
| Bronze | `<ingestionId>/content.bin` | Exact payload bytes and versioned Bronze entry metadata on the same Blob write |
| Silver | `<ingestionId>/<silverRulesVersion>.json` | Complete existing Silver JSON result, including document rejections |
| Gold | `<goldRulesVersion>/<snapshotId>.json` | Complete existing Gold JSON snapshot, including private lineage |

Build keys from validated application IDs, supported versions, and fixed literals. For Bronze, use a single ASCII metadata value containing bounded Base64-encoded UTF-8 JSON for the existing `BronzeEntry`. This preserves the original Unicode filename without using it in a blob name. Base64 provides no confidentiality, so the metadata remains private. Check the maximum valid filename encoding against the Blob metadata limit and reject malformed stored metadata. Commit the metadata with the original payload in the same operation. A separate sidecar and commit marker would add objects, validation, and cleanup paths to a record that fits in one blob. [Blob metadata limits and format](https://learn.microsoft.com/en-us/rest/api/storageservices/fileservices/setting-and-retrieving-properties-and-metadata-for-blob-resources)

Use a private per-attempt temporary stream to complete the existing Bronze write callback before sending the upload. The callback enforces the application upload limit and produces the byte count and SHA-256 once. Use seekable private staging for generated JSON where needed to keep transfer memory bounded. Open staging files exclusively under private storage with fixed or generated names. Remove owned files promptly on ordinary error or cancellation, and document offline cleanup after process loss. Staging is never a read source.

### Make creation conditional at the service

Use SDK block-blob upload with `BlobRequestConditions.IfNoneMatch = ETag.All` and the final object's headers and metadata together. A single upload uses conditional Put Blob. For partitioned uploads use the SDK's attempt-specific block IDs and verify that the pinned SDK passes the condition and metadata to Put Block List. Only the caller's own ordered blocks may be committed. Verify both transfer paths against Azurite, including contenders uploading different bytes and cancellation before block commit. Success of Put Blob or Put Block List is the publication boundary. A preliminary existence check, process lock, overwrite, and copy/delete sequence cannot replace the conditional operation. [Conditional headers](https://learn.microsoft.com/en-us/rest/api/storageservices/specifying-conditional-headers-for-blob-service-operations), [Put Block List](https://learn.microsoft.com/en-us/rest/api/storageservices/put-block-list), [Azure SDK upload behavior](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/storage/Azure.Storage.Blobs/src/BlockBlobClient.cs)

Recognize only the tested already-exists or failed create precondition response as a collision, and validate the committed winner before returning it. Bronze compares the attempted and winning entries through existing application logic. Silver keeps its verified Bronze source contract, and Gold compares the canonical manifest and exact Silver fingerprints. Map only an absent committed blob to a missing result. A missing container, authorization error, unrelated conflict, corrupt winner, or unconfirmed write is a storage failure. Use bounded SDK retries and pass cancellation through reads, local staging, and blob I/O. If a timeout or cancel overlaps the service commit, client observation alone cannot tell whether it committed. An identical later request resolves the stored winner. Never delete or overwrite the target on error or cancellation. Uncommitted blocks may remain temporarily and are ignored by normal reads. [Blob concurrency](https://learn.microsoft.com/en-us/azure/storage/blobs/concurrency-manage), [Uncommitted block behavior](https://learn.microsoft.com/en-us/rest/api/storageservices/get-block-list)

### Preserve integrity and privacy on reads

Read Bronze metadata from properties and validate its format, identity, and byte count against the blob length. When streaming content, use metadata and payload from one download response. If multiple requests are required to read one artifact, pin the observed version with an ETag condition. Metadata and ETags do not replace Bronze SHA-256. Silver continues to verify the complete Bronze payload before parsing or replay. Share existing validation and stable serialization within Infrastructure where the local and Blob adapters need it. Preserve Gold's bounded read of the exact selected committed Silver version, validate its parsed result, and fingerprint the same bytes. Keep the existing public projections, row limits, and amount formatting.

Keep response and diagnostic behavior governed by the existing API contracts. Disable SDK diagnostic logging, request body logging, and URL-bearing SDK traces for the Blob client, and run Azurite without access logging or debug logs and with emulator telemetry disabled. Capture only existing operation and bounded outcome information. Test responses, logs, traces, and metric tags for leaks, including service error content and Blob names. Azure errors and import keys remain private.

### Keep emulator acceptance separate from the default test run

Pin a tested SDK release, SDK service API version, and official Azurite image tag. Run only the Blob service through Compose, publish port 10000 on host loopback, and mount a named volume at the emulator's data location. Leave API and test processes on the host. A contributor can run both on Windows or Linux with the emulator reachable over loopback. Keep the service API version check enabled.

Reuse the current xUnit integration project with an explicit Azurite opt-in and dedicated container names per test run. With opt-in enabled, missing or unreachable Azurite is a failure. The default local suite continues to run with no Docker requirement. Run concurrent tests with independent loopback hosts against the same three test containers. Exercise forced failures before and after the service commit with local request instrumentation where needed. Verify volume persistence by recreating the Compose service with the same volume and using fresh API processes. [Install and run Azurite](https://learn.microsoft.com/en-us/azure/storage/common/storage-install-azurite)

## Risks / Trade-offs

- Local staging adds disk I/O, and block transfers use temporary space in Azurite. Bound work through the existing pipeline limits and SDK transfer settings. Test cleanup and preserve committed objects.
- Blob metadata is bounded and returned as headers. Exercise the longest supported Unicode filename, empty payloads, and malformed metadata in acceptance. Keep service traffic and stored data local.
- A successful emulator test establishes behavior for the pinned local setup. Azure Blob Storage is the managed service with cloud identity, networking, durability, and transaction billing. ADLS Gen2 is Blob Storage with hierarchical namespace capabilities, including directory operations and ACLs. Azurite exercises Blob APIs and does not emulate ADLS Gen2. Any future Azure verification needs approval for resources and costs and must test service version, identity and access policy, networking, failure behavior, and relevant HNS semantics. [Azurite differences](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite), [ADLS Gen2 multi-protocol access](https://learn.microsoft.com/en-us/azure/storage/blobs/data-lake-storage-multi-protocol-access)

## Migration Plan

Existing installations keep their filesystem provider and datasets. For local Blob testing, start the Compose service with its named volume, select `AzureBlob` in Development, and import synthetic fixtures. Recreate the service without deleting the volume to verify persistence. Switch back to `FileSystem` or remove the provider override to resume the existing workflow. Retain the emulator volume when switching, since datasets are independent and this change includes no data copy between them.
