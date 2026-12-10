# Tasks

## 1. Solution and build baseline

- [x] 1.1 Create `FiscalDataPlatform.slnx` with the four production projects and two xUnit v3 test projects. Configure the direct references from the design. Verify `dotnet --version` resolves to an SDK allowed by `global.json` and `dotnet sln FiscalDataPlatform.slnx list` shows all six projects. Covers **Local backend verification** and **Enforced dependency direction**.
- [x] 1.2 Add `Directory.Build.props`, `Directory.Packages.props`, and `.editorconfig` with the shared build policy in the design. Verify restore and Release build succeed, all six projects inherit nullable and analyzer settings, and direct package versions are centralized. Covers **Local backend verification**.
- [x] 1.3 Add unit tests for the exact project graph and the core dependency policy. Verify they accept the checked-in graph, reject synthetic forbidden project and framework/package references, and pass without a running host. Covers **Enforced dependency direction**.
- [x] 1.4 Update the README with the existing SDK policy and root-level restore, build, and test commands. Verify the commands run as documented and the README reflects actual SDK resolution. Covers **Local backend verification**.
- [x] 1.5 Evaluate effective MSBuild project, package, and framework references in the architecture tests. Verify the approved graph and prove that the checks see forbidden references from an imported props file. Covers **Enforced dependency direction**.

## 2. Host composition and HTTP diagnostics

- [x] 2.1 Set up the ASP.NET Core composition root with built-in DI and a `WebApplicationFactory` fixture in the integration test project. Register and map both health probes. Verify healthy responses, generic bodies, and readiness isolation by injecting an unhealthy readiness check. Covers **Liveness and readiness probes**.
- [x] 2.2 Map built-in OpenAPI in Development. Verify the JSON document contains the probe operations and response codes, and verify the same route returns 404 in Production. Covers **Local OpenAPI discovery**.
- [x] 2.3 Configure centralized exception handling, Problem Details, and structured logging. Use a test-only service override to trigger a request-path exception and verify the status, media type, response sanitization, and a single error event with the matching `traceId`. Covers **Safe and correlated exception responses**.
- [x] 2.4 Verify request cancellation through the real probe pipeline using a cancellable service override controlled by the test. Wait for the operation to start, abort the request, and assert cancellation reaches the operation without an unexpected-failure response or error event. Covers **Request cancellation is preserved**.
- [x] 2.5 Exercise an `OperationCanceledException` while the request token is active. Verify a sanitized HTTP 500 and a single error event with the same `traceId`. Covers **Safe and correlated exception responses** and the active-request branch of **Request cancellation is preserved**.

## 3. End-to-end verification

- [x] 3.1 From a clean checkout with NuGet access, run `dotnet restore FiscalDataPlatform.slnx`, `dotnet build FiscalDataPlatform.slnx -c Release --no-restore`, and `dotnet test FiscalDataPlatform.slnx -c Release --no-build`. Verify both suites discover and pass tests without external services. Start the API locally and smoke-test both health routes and Development OpenAPI. Record the SDK, commands, results, and scenario evidence for review. Covers **Local backend verification** and the operational contracts in **API diagnostics**.

## Verification evidence

- `dotnet --version` resolved SDK `10.0.401`.
- The three commands in task 3.1 succeeded in a clean source copy. The Release build reported zero warnings and zero errors. All 13 unit tests and 9 integration tests passed without Docker, databases, or cloud services.
- The unit suite verified the approved references for all six projects and rejected synthetic dependencies from the core to Infrastructure, ASP.NET Core, EF Core, and Azure storage.
- The integration suite verified healthy and unhealthy probes, OpenAPI in Development and its absence outside Development, a sanitized HTTP 500 and a single correlated error log, and propagation of request cancellation without an unexpected-failure response or log.
- The compiled API responded with HTTP 200 on `/health/live`, `/health/ready`, and `/openapi/v1.json` in a local Development smoke test over HTTP.

### Verification follow-up

- Task 1.5 used the existing SDK's `dotnet msbuild -getItem` command for the test build configuration. The evaluated graph matched the approved references for all six projects. A single synthetic project verified that the checks detect project, framework, and package references imported through `Directory.Build.props`, including Infrastructure, ASP.NET Core, EF Core, and Azure storage.
- Task 2.5 verified that an `OperationCanceledException` from the readiness probe with an active request token returned sanitized HTTP 500 Problem Details and exactly one error event with the matching `traceId`. The client-abort test also passed.
- With SDK `10.0.401`, `dotnet restore FiscalDataPlatform.slnx`, `dotnet build FiscalDataPlatform.slnx -c Release --no-restore`, and `dotnet test FiscalDataPlatform.slnx -c Release --no-build` succeeded. The build had zero warnings and zero errors. All 9 unit tests and 10 integration tests passed. `openspec validate bootstrap-backend --strict` passed.
- Pre-archive verification restored the exact `Microsoft.NET.Sdk` declaration check for Domain and Application alongside the effective MSBuild reference checks. In a temporary copy, both assertions rejected `Microsoft.NET.Sdk.Razor`. The Release build had zero warnings and zero errors, and all 11 unit tests and 10 integration tests passed.
