# api-diagnostics Specification

## Purpose

Let developers discover the API locally and let callers and operators distinguish availability, readiness, and request failures without exposing internal details.

## Requirements

### Requirement: Liveness and readiness probes
The API SHALL expose separate process liveness and readiness probes without exposing configuration, dependency details, or exceptions in either response.

#### Scenario: Healthy host responds to both probes
- **WHEN** a caller sends `GET /health/live` and `GET /health/ready` to a healthy host
- **THEN** both probes return HTTP 200 without requiring external dependencies in the initial backend

#### Scenario: Readiness failure preserves liveness
- **GIVEN** a running host with an unhealthy readiness check supplied by the test fixture
- **WHEN** a caller requests both probes
- **THEN** `/health/ready` returns HTTP 503 with a generic status body and `/health/live` returns HTTP 200

### Requirement: Local OpenAPI discovery
The API SHALL serve a JSON OpenAPI document at `GET /openapi/v1.json` only in the Development environment. The document SHALL include both health probe paths and their supported response codes.

#### Scenario: Discover probe operations in Development
- **WHEN** a caller requests the document in Development
- **THEN** HTTP 200 returns a parseable OpenAPI document that describes HTTP 200 for liveness and HTTP 200 and 503 for readiness

#### Scenario: OpenAPI exposure outside Development
- **WHEN** a caller requests the document outside Development
- **THEN** the route returns HTTP 404

### Requirement: Safe and correlated exception responses
An unexpected request exception before response headers are sent SHALL produce a sanitized HTTP 500 Problem Details document for JSON clients and one structured error event for that failure. Both SHALL carry the same nonempty request trace identifier.

#### Scenario: Unexpected failure returns sanitized Problem Details
- **GIVEN** a test fixture that makes request processing throw an exception with a recognizable synthetic message before starting a response
- **WHEN** a caller makes the request and accepts `application/problem+json`
- **THEN** the response uses `application/problem+json` and contains `type`, a generic `title`, `status` equal to 500, and a `traceId` extension
- **AND** the body contains no stack trace, internal exception type, synthetic exception message, credentials, or request payload
- **AND** one structured error event records the same `traceId` without credentials or request payloads

### Requirement: Request cancellation is preserved
A canceled request SHALL propagate cancellation to asynchronous work initiated by the request. An exception caused by request cancellation SHALL avoid the unexpected-failure response and error event.

#### Scenario: Client abort cancels outstanding work
- **GIVEN** a request in the test fixture is awaiting an operation that observes the request cancellation token
- **WHEN** the client aborts the request
- **THEN** the waiting operation observes cancellation and the server neither attempts to write an HTTP 500 Problem Details response nor records the abort as an unexpected application failure
