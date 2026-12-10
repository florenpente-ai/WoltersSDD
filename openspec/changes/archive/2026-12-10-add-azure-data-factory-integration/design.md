# Design

## Context

The existing local pipeline runs through `POST /api/pipelines/bronze-silver-gold` in Development on direct loopback. `PipelineOrchestrator` attempts Silver once per selected Bronze ingestion in request order and gates Gold on every Silver result completing successfully. The canonical `local-pipeline-orchestration` specification and the README describe the runtime contract.

## Documentation approach

Put the walkthrough next to the current local pipeline section in the README and reuse its startup, Bronze upload, and Azurite instructions. Keep the example inline so learners can read it alongside the explanation.

| ADF concept | Relationship to the local exercise |
| --- | --- |
| Pipeline and activities | The request initiates one pipeline execution. Each selected ID produces a Silver activity, and Gold is the final dependent activity. In ADF a pipeline groups activities, each of which defines a unit of work. |
| Parameters | The local request supplies `ingestionIds` in execution order. An ADF array parameter can supply the same selection to a ForEach. |
| ForEach and dependencies | ADF sets `isSequential` to `true` to express the local Silver loop and uses a `Succeeded` dependency on the loop to gate Gold. The current item is available to a real ADF activity through `@item()`. |
| Retry policies | An ADF activity policy can retry an eligible failed activity. The local exercise resubmits the same pipeline request after correcting the cause. The existing processors resolve committed results on replay. |
| Failure handling | ADF decides which branches to take from activity status. A real ADF graph can use a Fail activity to surface a logical failure. The local execution summary can report `status: failed` inside HTTP 200, so read the summary before judging the outcome. A published document rejection completes Silver and contributes to Gold quality accounting. |
| Linked services and datasets | A linked service describes a connection to a data store or compute service. A dataset identifies data used by an activity, such as files in a folder at that store. In a conceptual Copy Activity, the linked service identifies the store and the dataset identifies the files. In the local exercise, application configuration selects the provider and Bronze IDs select already committed inputs. |
| Integration runtime | ADF uses an integration runtime for data movement, activity dispatch, or supported compute. A self-hosted integration runtime participates in the Azure Data Factory service. Here the local .NET process runs the fiscal work, and Azurite emulates Blob Storage. |
| Monitoring | ADF Monitor shows pipeline runs and activity runs. The local execution summary provides activity order, outcomes, and publication dispositions. Its `correlationId` connects the summary to the structured execution log. |

[Microsoft Learn on pipelines and activities](https://learn.microsoft.com/en-us/azure/data-factory/concepts-pipelines-activities) · [ForEach](https://learn.microsoft.com/en-us/azure/data-factory/control-flow-for-each-activity) · [Failure paths](https://learn.microsoft.com/en-us/azure/data-factory/tutorial-pipeline-failure-error-handling) · [Datasets and linked services](https://learn.microsoft.com/en-us/azure/data-factory/concepts-datasets-linked-services) · [Integration runtimes](https://learn.microsoft.com/en-us/azure/data-factory/concepts-integration-runtime) · [Monitoring](https://learn.microsoft.com/en-us/azure/data-factory/monitor-visually)

## Illustrative ADF pipeline JSON

The real Azure Data Factory service does not execute this educational definition locally. The `Wait` activities mark the positions of the Silver and Gold steps. They express control flow and perform only a delay in ADF. The existing local API executes all fiscal processing in the walkthrough. [Microsoft Learn on Wait activities](https://learn.microsoft.com/en-us/azure/data-factory/control-flow-wait-activity)

```json
{
  "name": "BronzeToGoldIllustration",
  "properties": {
    "description": "Educational control-flow example. Wait activities stand in for local processor calls.",
    "parameters": {
      "ingestionIds": {
        "type": "Array"
      }
    },
    "activities": [
      {
        "name": "ForEachSilverInput",
        "type": "ForEach",
        "typeProperties": {
          "isSequential": true,
          "items": {
            "value": "@pipeline().parameters.ingestionIds",
            "type": "Expression"
          },
          "activities": [
            {
              "name": "SilverPlaceholder",
              "type": "Wait",
              "typeProperties": {
                "waitTimeInSeconds": 1
              }
            }
          ]
        }
      },
      {
        "name": "GoldPlaceholder",
        "type": "Wait",
        "dependsOn": [
          {
            "activity": "ForEachSilverInput",
            "dependencyConditions": [
              "Succeeded"
            ]
          }
        ],
        "typeProperties": {
          "waitTimeInSeconds": 1
        }
      }
    ]
  }
}
```

Read the graph from `ingestionIds` to `ForEachSilverInput` and then to `GoldPlaceholder`. The loop visits one array item per iteration. Gold becomes eligible only when the loop reports `Succeeded`. Retry policies and failure handling are teaching topics in the walkthrough. The JSON uses successful placeholders to demonstrate the dependency shape.

## Local walkthrough

1. From the repository root, start the API in Development on `http://localhost:5080` using the existing README instructions. Import `samples/bronze/invoices.csv` and `samples/bronze/invoices.json` through the Bronze API using different import keys. Save the two returned `ingestionId` values in `$csvId` and `$jsonId`.
2. Run the existing orchestrator with those IDs in the desired Silver order.

```powershell
$pipelineUrl = 'http://localhost:5080/api/pipelines/bronze-silver-gold'
$selection = @{ ingestionIds = @($csvId, $jsonId) } | ConvertTo-Json -Compress
$run = Invoke-RestMethod -Method Post -Uri $pipelineUrl -ContentType 'application/json' -Body $selection
$run.activities | Select-Object name, status, silverBusinessStatus, publicationDisposition, failureCode
$run.goldReference.snapshotId
$run.correlationId
```

3. Submit the same body again. For a fresh selection, the first run publishes the results and the second reports `replayed` with the same Gold snapshot ID. Copy the `correlationId` from a run and find the matching structured execution log.
4. Try a separate request with a well-formed but absent Bronze ID before a valid ID. The missing-source Silver activity reports `failed` with `bronze_ingestion_not_found`. The next Silver activity can complete and Gold reports `blocked`, even though the API returns HTTP 200. If a valid Bronze entry contains malformed JSON, Silver can instead publish a `document_rejected` result. In that case Silver completes, and Gold accounts for the rejection if all other Silver activities complete.

## Verification

Check the table and sample against Microsoft Learn and the observable local API contract. Parse the inline JSON and inspect its array parameter, sequential loop, and success dependency. Run the walkthrough locally against the existing API and identify the observed results as local evidence. Azure Data Factory execution and Azure runtime verification are outside the scope of the change.

During proposal review, the inline JSON parsed successfully and matched the expected graph. A loopback run using temporary filesystem storage confirmed ordered Silver activity results, Gold success and blocking, the same Gold snapshot ID on replay, document rejection in Gold quality totals, and correlation with the structured log. The existing Release test binaries reported 190 passed and 11 opt-in Azurite cases skipped. The Docker engine was unavailable for the opt-in cases.

After approval, the README JSON parsed and matched the design example. All four README PowerShell blocks ran in order against the local Release API on an isolated loopback port with temporary filesystem roots. The run confirmed ordered publication, replay without a new snapshot, a committed rejection counted by Gold, Gold blocking after a missing source, and matching correlation in the log. The Release build passed with zero warnings and errors. The test suite reported 190 passed and 11 opt-in Azurite cases skipped because the Docker engine was unavailable. Strict OpenSpec validation and `git diff --check` passed. SHA-256 comparisons confirmed that the seven canonical specifications, application source, tests, and dependency configuration were unchanged.
