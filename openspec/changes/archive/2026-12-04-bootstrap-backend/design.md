# Design

## Context

The repository has OpenSpec configuration and no application projects or established API. `global.json` already selects SDK `10.0.401` with `latestPatch`, and `dotnet --version` resolves to `10.0.401` in the setup environment. The README still describes the earlier placeholder. Update its setup section during implementation with the verified policy and commands. See [the proposal](proposal.md) for scope.

## Goals / Non-Goals

**Goals.** Establish four enforceable production project boundaries, one runnable host, and a local test baseline for future fiscal work. Provide the initial HTTP operational contracts in [API diagnostics](specs/api-diagnostics/spec.md).

**Non-Goals.** Define invoice rules, build data adapters, or deploy the backend. The [proposal](proposal.md) lists the deferred capabilities.

## Decisions

### Architecture and dependency rules

Use pragmatic Clean Architecture in a single deployable ASP.NET Core application. Compile-time boundaries protect fiscal logic as the API, processing, and storage responsibilities grow. Starting with four production projects adds files and reference rules before any domain behavior exists, so projects can remain small until a concrete feature needs them.

| Approach | Benefits | Trade-off and decision |
| --- | --- | --- |
| Four-project Clean Architecture | Compiler-visible boundaries, isolated domain tests, and an explicit place for adapters. | Accept the initial project overhead. Add interfaces only when an application use case needs a boundary. |
| Vertical Slice Architecture | Groups each feature's route and use-case code for easier navigation and localized changes. | Slice organization alone leaves cross-feature and core-to-adapter dependencies to convention. Revisit feature folders when real use cases arrive. That organization can coexist with the project boundaries and needs no mediator package. |
| Simpler modular monolith | A single deployable project with internal namespaces and folders has the lowest initial setup cost. | Enforcement would depend more on review or extra rules inside the assembly. Retain the single deployment model with the four project boundaries requested for the backend. |

Use `FiscalDataPlatform.slnx` at the root and SDK-style `net10.0` projects. The table defines the initial exact set of direct project references. Review changes to the graph alongside the feature that needs them. [Microsoft .NET 10 solution format](https://learn.microsoft.com/en-us/dotnet/core/compatibility/sdk/10.0/dotnet-new-sln-slnx-default).

| Project | Location | Direct project references | Responsibility |
| --- | --- | --- | --- |
| `FiscalDataPlatform.Domain` | `src/` | None | Future fiscal invariants and domain types. |
| `FiscalDataPlatform.Application` | `src/` | Domain | Future use cases and the ports they require. |
| `FiscalDataPlatform.Infrastructure` | `src/` | Application | Future external adapters implementing application ports. |
| `FiscalDataPlatform.Api` | `src/` | Application, Infrastructure | HTTP and host composition. Infrastructure is referenced for composition only. |
| `FiscalDataPlatform.UnitTests` | `tests/` | Domain, Application | Isolated core tests and project boundary checks. |
| `FiscalDataPlatform.IntegrationTests` | `tests/` | API | Test host and HTTP pipeline integration tests. |

Keep Domain and Application free of web, database, and cloud package and framework references. Test the reference policy without an architecture-test package, using the checked-in project definitions and a small negative fixture that verifies forbidden references are rejected. The API uses `WebApplication.CreateBuilder` and the built-in container as the composition root. Keep registrations next to the host until a layer has a cohesive set of services to register. Use constructor injection for concrete dependencies and choose lifetimes deliberately when services arrive. Generic repositories, a service locator, premature CQRS, and a microservice deployment would add contracts or operational overhead before there is a use case for them.

### HTTP and operational behavior

- **Health.** Use built-in ASP.NET Core health services and middleware with separate GET probe endpoints and generic status output. Liveness excludes readiness checks. Readiness selects checks tagged `ready`. With no required dependencies, a responding host is initially ready. A test-only unhealthy `ready` check verifies HTTP 503 and liveness isolation. [ASP.NET Core health checks](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/health-checks?view=aspnetcore-10.0).
- **OpenAPI.** Use the first-party `Microsoft.AspNetCore.OpenApi` package with `AddOpenApi` and map the document in Development only. Document the two health GET operations and status codes. Use a small document transformer if the health middleware mappings do not contribute operation metadata to the generator. A hosted documentation UI and build-time document generation can wait until there is a consumer for either. [ASP.NET Core OpenAPI generation](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0).
- **Exceptions and structured logs.** Use `AddProblemDetails`, exception middleware, and a focused `IExceptionHandler` for unexpected faults. Use the same sanitized HTTP contract in all environments. For the JSON response use `type` set to `about:blank`, title `Internal Server Error`, HTTP and body status 500, and `traceId`. Use the current activity trace identifier with the HTTP request identifier as fallback. Emit one structured `ILogger` error from the handler using that identifier and a stable event name. Retain .NET 10 suppression of duplicate middleware diagnostics for handled failures. Omit exception text and payloads from the logged fields. Use framework handling for aborts and already-started responses because their HTTP response cannot safely be replaced. Expected client errors can get explicit HTTP mappings when a feature defines them. Controller filters would cover only part of the pipeline. [ASP.NET Core exception handling](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/error-handling?view=aspnetcore-10.0).
- **Async and cancellation.** Pass the request token into any asynchronous request work and forward it to downstream I/O. Use async APIs for I/O and avoid blocking on tasks, wrapping synchronous I/O in `Task.Run`, or scheduling fire-and-forget request work. Treat `OperationCanceledException` associated with an aborted request as cancellation. Unexpected cancellations while the request is still active follow the normal error path. This change adds no outbound calls or retry policy. Keep structured fields compatible with future OpenTelemetry correlation.

### Shared build and test setup

Keep the SDK policy in `global.json`. Use root `Directory.Build.props` for shared `net10.0`, nullable reference types, implicit usings, and SDK analyzers with analysis level `10.0`. Enable code style enforcement in builds and use `.editorconfig` for C# style and diagnostic severity. Keep the baseline warning-free and avoid adding external analyzer packages. Use `Directory.Packages.props` for direct NuGet versions and select stable, compatible packages at implementation. [NuGet Central Package Management](https://learn.microsoft.com/en-us/nuget/consume-packages/central-package-management).

Use xUnit v3 with the VSTest adapter and test SDK for a single `dotnet test` command under the existing SDK setup. Use `Microsoft.AspNetCore.Mvc.Testing` 10.x and `WebApplicationFactory` for the HTTP integration suite. Keep fault and cancellation injection and log capture in the test fixture. Replace `HealthCheckService` in the fixture for fault and cancellation cases so the existing probe route exercises the real middleware without adding diagnostic routes. These dependencies cover test discovery and hosting the real pipeline. [xUnit v3 test tooling](https://xunit.net/docs/getting-started/v3/getting-started).

## Risks / Trade-offs

- Project boundaries can turn into ceremony. Keep empty layers free of placeholder types and exercise the dependency policy without inventing invoice rules.
- The readiness probe has limited meaning until the host gains required dependencies. Later deployment work must define which adapters affect readiness and verify the resulting probe behavior.
- Exception logging and middleware diagnostics can overlap. Capture structured events in the test host and assert one event per unexpected fault and none for client aborts. Use an explicit signal that the test operation has started before aborting the request to avoid timing-dependent assertions.
- Local checks cover the contracts in this change. A future Azure deployment must separately verify probe wiring, network exposure, and telemetry collection in that environment.

## Migration Plan

Introduce the solution and run the documented restore, Release build, tests, and local smoke checks. There is no existing runtime, persisted data, or cloud deployment to migrate. Rollback consists of reverting the backend bootstrap changes before downstream work depends on them.
