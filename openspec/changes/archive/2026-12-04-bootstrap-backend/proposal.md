# Proposal

## Why

FiscalDataPlatform needs a runnable .NET 10 backend before invoice processing can be specified and implemented against it. Establishing dependency boundaries, HTTP diagnostics, and local verification now gives future fiscal work a consistent place to build and test business rules.

## What Changes

- Establish a single ASP.NET Core host with Domain, Application, Infrastructure, and API projects, explicit project references, and a single dependency injection composition root.
- Provide liveness and readiness probes, a Development-only OpenAPI document, and centralized Problem Details for unexpected request failures with structured diagnostics.
- Standardize the .NET build with shared nullable and analyzer settings, EditorConfig, and Central Package Management. Preserve the existing .NET 10 SDK selection policy.
- Add xUnit unit and integration test projects and a local restore, build, and test workflow. Exercise the real HTTP pipeline using test-only inputs and overrides.
- Exclude invoice processing, EF Core providers and migrations, Azure and Docker setup, CI pipelines, Angular, authentication, and telemetry exporters from this change. Local verification requires no cloud resources or cloud spending.

## Capabilities

### New Capabilities

- `backend-foundation` covers the locally verifiable build, dependency boundaries, and test setup.
- `api-diagnostics` covers health probes, OpenAPI discovery, and safe HTTP exception diagnostics.

### Modified Capabilities

## Impact

This adds a backend solution, shared .NET configuration, six projects, and three HTTP endpoints. Review the four-project boundary within one deployable host, the probe and OpenAPI routes, and the HTTP error contract documented in the design and specs.
