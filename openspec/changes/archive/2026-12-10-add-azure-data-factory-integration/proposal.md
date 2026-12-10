# Proposal

## Why

FiscalDataPlatform already provides an executable local Bronze-to-Gold pipeline. An educational walkthrough can use that familiar workflow to explain how Azure Data Factory (ADF) models orchestration.

## What Changes

- Add a short walkthrough to the repository documentation next to the existing local pipeline instructions. Use the existing Development API and synthetic Bronze fixtures to demonstrate ordered processing, failure handling, replay, and diagnostics.
- Explain how ADF pipelines, activities, parameters, sequential ForEach, dependencies, retry policies, failure handling, linked services, datasets, integration runtimes, and monitoring relate to the example.
- Include a small illustrative ADF pipeline JSON definition. The real Azure Data Factory service does not execute this example locally. The .NET orchestrator runs the exercise.

## Capabilities

The change introduces zero runtime capabilities and changes zero canonical requirements. OpenSpec skips the delta spec for this documentation-only change.

## Impact

The exercise uses the current .NET 10 backend with filesystem storage by default and the existing Azurite option for Blob emulation. The scope excludes cloud services, infrastructure templates, application deployment, cloud identity and permissions, hosted routes, and an ADF emulator. The walkthrough requires no Azure subscription and incurs no Azure costs.
