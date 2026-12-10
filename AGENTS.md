# Agent instructions for FiscalDataPlatform

## Scope and approval

- Follow the user's current scope and preserve existing work. Project documentation, OpenSpec artifacts, and code comments must be in English.
- Use OpenSpec for every significant functional change. Start from the current specs in `openspec/specs/` and prepare a proposal, delta specs, design, and tasks under `openspec/changes/<change>/` before implementation.
- Validate the proposed change with `openspec validate <change> --strict`, present it for human review, and wait for explicit human approval before implementing it. A completed artifact, a successful validation, or a request to prepare a proposal does not constitute implementation approval. If the agreed scope or behavior changes materially, update the artifacts and seek approval for the revised scope before continuing the affected work.
- Keep requirements and scenarios traceable to implementation tasks and automated tests or verification evidence. Verify the approved scenarios before syncing the relevant specs and archiving the completed change in OpenSpec.
- Never commit or push without explicit human approval. Obtain explicit authorization before provisioning Azure resources or starting work that incurs cloud costs.

## Engineering

- Use .NET 10, ASP.NET Core, EF Core, Angular, and the agreed local tooling. Keep domain and application logic independent of API, storage, and orchestration adapters. Apply DDD where business rules benefit from it. Follow SOLID, KISS, YAGNI, and DRY without adding speculative abstractions.
- Preserve original synthetic invoice files in Bronze, validate and deduplicate in Silver, and calculate fiscal aggregates in Gold. Make ingestion and processing safe to retry. Document data contracts, validation and rejection behavior, deduplication semantics, and aggregation rules in the relevant specs.
- Prioritize local development and automated tests. Keep Azure Data Factory and Azure Data Lake Storage Gen2 work scoped to approved cloud scenarios. Explain portability and cost trade-offs in the design.
- Validate untrusted input at system boundaries. Use synthetic data only. Keep credentials, secrets, and machine-local configuration out of version control. Exclude credentials and raw invoice payloads from telemetry.
- Use asynchronous I/O and propagate cancellation where appropriate. Consider throughput, failure recovery, and observability at pipeline boundaries. Use OpenTelemetry for signals that help diagnose imports, transformations, and API requests.
- Cover business rules and failure paths with automated tests. Use xUnit for .NET tests and document the verification you ran and any checks you could not run.
