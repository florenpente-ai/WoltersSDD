# backend-foundation Specification

## Purpose

Give contributors a reproducible .NET 10 backend build and test workflow while keeping business rules independent of the host and external systems.

## Requirements

### Requirement: Local backend verification
The repository SHALL provide a .NET 10 backend solution with both unit and integration test suites that can be restored, built, and run from the repository root using the documented prerequisites.

#### Scenario: Verify a clean checkout locally
- **GIVEN** a clean checkout with an SDK accepted by `global.json` and access to the configured NuGet sources for restore
- **WHEN** a contributor runs the documented restore, Release build, and test commands
- **THEN** the solution builds with nullable checks and configured analyzers enabled, and both test projects discover and pass tests without Docker, databases, Azure services, or cloud credentials

### Requirement: Enforced dependency direction
The backend SHALL enforce the approved project dependency graph so that the core can be built and tested independently of the HTTP host and infrastructure adapters.

#### Scenario: Verify the project dependency graph
- **WHEN** the automated boundary check inspects the backend project graph
- **THEN** it accepts the approved graph and rejects a graph containing a forbidden edge such as Application referencing Infrastructure or Domain referencing API

#### Scenario: Verify dependency isolation in unit tests
- **WHEN** the unit suite exercises the dependency boundary
- **THEN** its test process requires neither a running API host nor infrastructure and verifies that the core projects have no direct dependencies on the web host, database libraries, or cloud SDKs
