using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class ApiDiagnosticsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string LivenessPath = "/health/live";
    private const string ReadinessPath = "/health/ready";
    private const string OpenApiPath = "/openapi/v1.json";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly WebApplicationFactory<Program> _factory;

    public ApiDiagnosticsTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Theory]
    [InlineData(LivenessPath)]
    [InlineData(ReadinessPath)]
    public async Task Healthy_host_returns_a_generic_healthy_status(string path)
    {
        using var client = _factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync(path, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    [Fact]
    public async Task Readiness_failure_does_not_affect_liveness()
    {
        await using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHealthChecks().AddCheck("synthetic dependency",
                () => HealthCheckResult.Unhealthy("synthetic failure detail"), tags: ["ready"])));
        using var client = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var readiness = await client.GetAsync(ReadinessPath, cancellationToken);
        using var liveness = await client.GetAsync(LivenessPath, cancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);
        Assert.Equal("Unhealthy", await readiness.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);
        Assert.Equal("Healthy", await liveness.Content.ReadAsStringAsync(cancellationToken));
    }

    [Fact]
    public async Task Development_openapi_documents_probe_operations()
    {
        await using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var client = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync(OpenApiPath, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("openapi").GetString()));
        var paths = document.RootElement.GetProperty("paths");
        var liveResponses = paths.GetProperty(LivenessPath).GetProperty("get").GetProperty("responses");
        var readyResponses = paths.GetProperty(ReadinessPath).GetProperty("get").GetProperty("responses");
        Assert.Collection(liveResponses.EnumerateObject(), result => Assert.Equal("200", result.Name));
        Assert.Equal(["200", "503"], readyResponses.EnumerateObject().Select(result => result.Name).Order());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Openapi_is_unavailable_outside_development(string environment)
    {
        await using var factory = _factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(OpenApiPath, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task Unexpected_failure_returns_sanitized_problem_details_and_one_correlated_error(string environment)
    {
        var failure = new InvalidOperationException("synthetic failure containing private data");
        var logs = new ErrorLogCapture();
        await using var factory = WithHealthService(environment, logs, _ => throw failure);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        using var response = await client.GetAsync(ReadinessPath, TestContext.Current.CancellationToken);

        await AssertSanitizedFailureAsync(response, logs, failure);
    }

    [Fact]
    public async Task Unexpected_cancellation_with_an_active_request_returns_a_correlated_500()
    {
        var failure = new OperationCanceledException("synthetic cancellation containing private data");
        var logs = new ErrorLogCapture();
        bool? requestWasAborted = null;
        await using var factory = WithHealthService("Production", logs, requestAborted =>
        {
            requestWasAborted = requestAborted.IsCancellationRequested;
            return Task.FromException<HealthReport>(failure);
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        using var response = await client.GetAsync(ReadinessPath, TestContext.Current.CancellationToken);

        Assert.False(requestWasAborted);
        await AssertSanitizedFailureAsync(response, logs, failure);
    }

    [Fact]
    public async Task Client_abort_cancels_the_probe_without_an_unexpected_failure()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new ErrorLogCapture();
        await using var factory = WithHealthService("Production", logs, async cancellationToken =>
        {
            started.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);
        });
        var testToken = TestContext.Current.CancellationToken;
        using var clientAbort = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        var request = factory.Server.SendAsync(context => context.Request.Path = ReadinessPath, clientAbort.Token);

        var probeToken = await started.Task.WaitAsync(RequestTimeout, testToken);
        await clientAbort.CancelAsync();
        var serverResult = await request.WaitAsync(RequestTimeout, testToken);

        Assert.True(probeToken.IsCancellationRequested);
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, serverResult.Response.StatusCode);
        Assert.Null(serverResult.Response.ContentType);
        Assert.Empty(logs.Entries);
    }

    private static async Task AssertSanitizedFailureAsync(
        HttpResponseMessage response, ErrorLogCapture logs, Exception failure)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(failure.Message, body);
        Assert.DoesNotContain(failure.GetType().Name, body);
        using var document = JsonDocument.Parse(body);
        var problem = document.RootElement;
        Assert.Equal("about:blank", problem.GetProperty("type").GetString());
        Assert.Equal("Internal Server Error", problem.GetProperty("title").GetString());
        Assert.Equal(500, problem.GetProperty("status").GetInt32());
        Assert.False(problem.TryGetProperty("detail", out _));
        var traceId = problem.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(traceId));

        var log = Assert.Single(logs.Entries);
        Assert.Equal("UnexpectedRequestFailure", log.EventId.Name);
        Assert.Equal(traceId, log.TraceId);
        Assert.Null(log.Exception);
        Assert.DoesNotContain(failure.Message, log.Message);
    }

    private WebApplicationFactory<Program> WithHealthService(string environment, ErrorLogCapture logs,
        Func<CancellationToken, Task<HealthReport>> handler) => _factory.WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment(environment);
        builder.ConfigureLogging(logging => logging.AddProvider(logs));
        builder.ConfigureTestServices(services => services.Replace(
            ServiceDescriptor.Singleton<HealthCheckService>(new DelegatingHealthCheckService(handler))));
    });

    private sealed class DelegatingHealthCheckService(Func<CancellationToken, Task<HealthReport>> handler)
        : HealthCheckService
    {
        public override Task<HealthReport> CheckHealthAsync(
            Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default) =>
            handler(cancellationToken);
    }
}
