using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Pipeline;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Bronze;
using FiscalDataPlatform.Infrastructure.Gold;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class PipelineApiTests(WebApplicationFactory<Program> application)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "/api/pipelines/bronze-silver-gold";
    private const string GoldRoute = "/api/gold/snapshots/v1";
    private static readonly string MissingId = new('f', 64);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Executes_multiple_ingestions_and_includes_document_rejection_in_Gold_quality()
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture(LogLevel.Information);
        await using var host = Host(roots, logs: logs);
        using var client = host.CreateClient();
        var rejected = await Upload(client, "[");
        var completed = await Upload(client, "[]");

        using var response = await Execute(client, [rejected.IngestionId, completed.IngestionId]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var execution = await response.Content.ReadFromJsonAsync<PipelineExecution>(Token);
        Assert.NotNull(execution);
        Assert.False(string.IsNullOrWhiteSpace(execution.CorrelationId));
        Assert.Equal("completed", execution.Status);
        Assert.Collection(execution.Activities,
            item => AssertActivity(item, rejected.IngestionId, SilverResult.DocumentRejected),
            item => AssertActivity(item, completed.IngestionId, SilverResult.Completed),
            item =>
            {
                Assert.Equal("gold", item.Name);
                Assert.Equal("gold", item.Type);
                Assert.Equal("completed", item.Status);
            });
        Assert.Equal(2, execution.GoldReference!.SourceCount);
        Assert.All(execution.Activities, activity => Assert.Equal("published", activity.PublicationDisposition));
        var completion = Assert.Single(logs.Entries,
            entry => entry.EventId.Name == "PipelineExecutionFinished"
                && entry.Properties.Any(property => property.Key == "CorrelationId"
                    && Equals(property.Value, execution.CorrelationId)));
        Assert.DoesNotContain(rejected.IngestionId, completion.Message);
        Assert.DoesNotContain(completed.IngestionId, completion.Message);
        Assert.DoesNotContain(completion.Properties, property =>
            property.Value?.ToString()?.Contains(rejected.IngestionId, StringComparison.Ordinal) == true
            || property.Value?.ToString()?.Contains(completed.IngestionId, StringComparison.Ordinal) == true);

        using var qualityResponse = await client.GetAsync(
            $"{GoldRoute}/{execution.GoldReference.SnapshotId}/quality", Token);
        Assert.Equal(HttpStatusCode.OK, qualityResponse.StatusCode);
        var quality = await qualityResponse.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(1, quality.GetProperty("quality").GetProperty("sources")
            .GetProperty("documentRejected").GetInt32());

        using var replay = await Execute(client, [rejected.IngestionId, completed.IngestionId]);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayed = await replay.Content.ReadFromJsonAsync<PipelineExecution>(Token);
        Assert.Equal(execution.GoldReference.SnapshotId, replayed!.GoldReference!.SnapshotId);
        Assert.All(replayed.Activities, activity => Assert.Equal("replayed", activity.PublicationDisposition));
    }

    [Fact]
    public async Task Valid_but_unavailable_ingestion_returns_known_failed_execution_summary()
    {
        using var roots = new Roots();
        await using var host = Host(roots);
        using var client = host.CreateClient();

        using var response = await Execute(client, [MissingId]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var wireSummary = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var result = wireSummary.Deserialize<PipelineExecution>(JsonSerializerOptions.Web);
        Assert.Equal("failed", result!.Status);
        Assert.Equal(PipelineFailureCodes.BronzeIngestionNotFound, result.Activities[0].FailureCode);
        Assert.Equal("failed", result.Activities[0].Status);
        Assert.Equal("blocked", result.Activities[1].Status);
        Assert.Null(result.GoldReference);
        Assert.All(wireSummary.GetProperty("activities").EnumerateArray(),
            activity => Assert.False(activity.TryGetProperty("publicationDisposition", out _)));
    }

    [Fact]
    public async Task Replay_after_partial_Silver_progress_reuses_files_and_completes_remaining_input()
    {
        using var roots = new Roots();
        var bronze = new FailOnceBronzeStore(roots.Bronze);
        await using var host = Host(roots, bronze: bronze);
        using var client = host.CreateClient();
        var first = await Upload(client, "[]");
        var second = await Upload(client, "[]");
        bronze.MissingOnceId = second.IngestionId;

        using var failed = await Execute(client, [first.IngestionId, second.IngestionId]);

        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        var failedRun = await failed.Content.ReadFromJsonAsync<PipelineExecution>(Token);
        Assert.Equal("failed", failedRun!.Status);
        Assert.Equal("completed", failedRun.Activities[0].Status);
        Assert.Equal(PipelineFailureCodes.BronzeIngestionNotFound, failedRun.Activities[1].FailureCode);
        Assert.Equal("blocked", failedRun.Activities[2].Status);
        var firstPath = Path.Combine(roots.Silver, first.IngestionId, "v1.json");
        var firstResult = await File.ReadAllBytesAsync(firstPath, Token);
        Assert.False(File.Exists(Path.Combine(roots.Silver, second.IngestionId, "v1.json")));
        Assert.False(Directory.Exists(roots.Gold));

        using var replay = await Execute(client, [first.IngestionId, second.IngestionId]);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayed = await replay.Content.ReadFromJsonAsync<PipelineExecution>(Token);
        Assert.Equal("completed", replayed!.Status);
        Assert.Equal(["replayed", "published", "published"],
            replayed.Activities.Select(activity => activity.PublicationDisposition));
        Assert.Equal(firstResult, await File.ReadAllBytesAsync(firstPath, Token));
        Assert.True(File.Exists(Path.Combine(roots.Silver, second.IngestionId, "v1.json")));
        Assert.True(File.Exists(Path.Combine(roots.Gold, "v1", replayed.GoldReference!.SnapshotId + ".json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_after_Gold_publication_failure_resolves_one_snapshot(bool commitBeforeFailure)
    {
        using var roots = new Roots();
        var backing = new LocalGoldStore(roots.Gold, roots.Bronze, roots.Silver);
        var fault = new FaultingSnapshotStore(backing, commitBeforeFailure);
        var logs = new ErrorLogCapture();
        await using var host = Host(roots, logs: logs, goldSnapshots: fault);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");
        var metadata = await Upload(client, "[]");

        using var first = await Execute(client, [metadata.IngestionId]);

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        var firstProblem = await first.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("gold", firstProblem.GetProperty("activityType").GetString());
        var firstSilver = await File.ReadAllBytesAsync(Path.Combine(roots.Silver, metadata.IngestionId, "v1.json"), Token);
        using var replay = await Execute(client, [metadata.IngestionId]);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var result = await replay.Content.ReadFromJsonAsync<PipelineExecution>(Token);
        Assert.Equal("completed", result!.Status);
        Assert.Equal(metadata.IngestionId, result.Activities[0].SilverResultReference!.IngestionId);
        Assert.Equal(firstSilver, await File.ReadAllBytesAsync(Path.Combine(roots.Silver, metadata.IngestionId, "v1.json"), Token));
        Assert.True(File.Exists(Path.Combine(roots.Gold, "v1", result.GoldReference!.SnapshotId + ".json")));
        Assert.Single(Directory.GetFiles(Path.Combine(roots.Gold, "v1"), "*.json"));
        Assert.Equal(commitBeforeFailure ? 1 : 2, fault.PublishCalls);
    }

    [Fact]
    public async Task Recognized_Silver_integrity_and_size_outcomes_use_stable_summary_codes()
    {
        using (var roots = new Roots())
        {
            await using var host = Host(roots);
            using var client = host.CreateClient();
            var metadata = await Upload(client, "[]");
            var payloadPath = Path.Combine(roots.Bronze, "committed", metadata.IngestionId, "content.bin");
            await File.WriteAllBytesAsync(payloadPath, "{}"u8.ToArray(), Token);

            using var integrity = await Execute(client, [metadata.IngestionId]);

            Assert.Equal(HttpStatusCode.OK, integrity.StatusCode);
            var execution = await integrity.Content.ReadFromJsonAsync<PipelineExecution>(Token);
            Assert.Equal(PipelineFailureCodes.BronzeIntegrityMismatch, execution!.Activities[0].FailureCode);
            Assert.Equal("blocked", execution.Activities[1].Status);
        }

        using (var roots = new Roots())
        {
            await using var host = Host(roots, maxSilverBytes: 1);
            using var client = host.CreateClient();
            var metadata = await Upload(client, "[]");

            using var oversized = await Execute(client, [metadata.IngestionId]);

            Assert.Equal(HttpStatusCode.OK, oversized.StatusCode);
            var execution = await oversized.Content.ReadFromJsonAsync<PipelineExecution>(Token);
            Assert.Equal(PipelineFailureCodes.SilverLimitExceeded, execution!.Activities[0].FailureCode);
            Assert.Equal("blocked", execution.Activities[1].Status);
        }
    }

    [Fact]
    public async Task Recognized_missing_Silver_result_and_Gold_limit_use_stable_summary_codes()
    {
        using (var roots = new Roots())
        {
            await using var host = Host(roots, goldSilverSource: new MissingSilverSource());
            using var client = host.CreateClient();
            var metadata = await Upload(client, "[]");

            using var missing = await Execute(client, [metadata.IngestionId]);

            Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
            var wireSummary = await missing.Content.ReadFromJsonAsync<JsonElement>(Token);
            var execution = wireSummary.Deserialize<PipelineExecution>(JsonSerializerOptions.Web);
            Assert.Equal(PipelineFailureCodes.SilverResultNotFound, execution!.Activities[1].FailureCode);
            Assert.Null(execution.GoldReference);
            Assert.False(wireSummary.GetProperty("activities")[1].TryGetProperty("publicationDisposition", out _));
        }

        using (var roots = new Roots())
        {
            await using var host = Host(roots, goldSilverSource: new OversizedGoldSource());
            using var client = host.CreateClient();
            var metadata = await Upload(client, "[]");

            using var exceeded = await Execute(client, [metadata.IngestionId]);

            Assert.Equal(HttpStatusCode.OK, exceeded.StatusCode);
            var execution = await exceeded.Content.ReadFromJsonAsync<PipelineExecution>(Token);
            Assert.Equal(PipelineFailureCodes.GoldLimitExceeded, execution!.Activities[1].FailureCode);
            Assert.Null(execution.GoldReference);
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.BadRequest)]
    [InlineData("null", HttpStatusCode.BadRequest)]
    [InlineData("{}", HttpStatusCode.BadRequest)]
    [InlineData("{\"ingestionIds\":null}", HttpStatusCode.BadRequest)]
    [InlineData("{\"ingestionIds\":[]}", HttpStatusCode.BadRequest)]
    [InlineData("{\"ingestionIds\":[\"bad\"]}", HttpStatusCode.BadRequest)]
    [InlineData("{\"ingestionIds\":[\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"]}", HttpStatusCode.BadRequest)]
    [InlineData("{\"ingestionIds\":[],\"extra\":true}", HttpStatusCode.BadRequest)]
    [InlineData("{\"INGESTIONIDS\":[\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"]}", HttpStatusCode.BadRequest)]
    [InlineData("{\"IngestionIds\":[\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"]}", HttpStatusCode.BadRequest)]
    [InlineData("not-json", HttpStatusCode.BadRequest)]
    public async Task Invalid_request_returns_400_before_storage_access(string? body, HttpStatusCode expected)
    {
        using var roots = new Roots();
        var storage = new CountingBronzeStore();
        var logs = new ErrorLogCapture(LogLevel.Information);
        await using var host = Host(roots, bronze: storage, logs: logs);
        using var client = host.CreateClient();

        using var response = await SendBody(client, body);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, storage.Reads);
        Assert.False(Directory.Exists(roots.Bronze));
        Assert.False(Directory.Exists(roots.Silver));
        Assert.False(Directory.Exists(roots.Gold));
        Assert.DoesNotContain(logs.Entries, entry => entry.EventId.Name == "PipelineExecutionFinished");
        Assert.DoesNotContain("private", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Excessive_source_count_and_request_body_return_413_before_storage_access()
    {
        using var roots = new Roots();
        var storage = new CountingBronzeStore();
        await using var host = Host(roots, bronze: storage);
        using var client = host.CreateClient();
        var ids = Enumerable.Range(0, GoldManifest.MaxSources + 1).Select(index => index.ToString("x64")).ToArray();

        using var sourceLimit = await Execute(client, ids);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, sourceLimit.StatusCode);
        var oversized = JsonSerializer.Serialize(new { ingestionIds = new[] { new string('a', 64) }, padding = new string('x', GoldManifest.MaxRequestBytes) });
        using var bodyLimit = await SendBody(client, oversized);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bodyLimit.StatusCode);
        Assert.Equal(0, storage.Reads);
    }

    [Fact]
    public async Task Unexpected_Silver_storage_exception_returns_sanitized_500_with_safe_activity_context()
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture();
        var failure = new ThrowingBronzeStore(new IOException("private endpoint, key and source information"));
        await using var host = Host(roots, logs: logs, bronze: failure);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        using var response = await Execute(client, [MissingId]);

        await AssertSanitizedFailure(response, logs, "silver");
    }

    [Fact]
    public async Task Unexpected_Gold_exception_returns_sanitized_500_with_safe_activity_context()
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture();
        await using var host = Host(roots, logs: logs,
            goldSnapshots: new ThrowingSnapshotStore(new IOException("private gold storage path and key")));
        using var client = host.CreateClient();
        var metadata = await Upload(client, "[]");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        using var response = await Execute(client, [metadata.IngestionId]);

        await AssertSanitizedFailure(response, logs, "gold");
    }

    [Fact]
    public async Task Non_development_and_remote_access_are_hidden()
    {
        using var roots = new Roots();
        await using (var nonDevelopment = Host(roots, environment: "Production"))
        using (var client = nonDevelopment.CreateClient())
        using (var response = await Execute(client, [MissingId]))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        await using var remote = Host(roots, peer: IPAddress.Parse("192.0.2.10"));
        using var remoteClient = remote.CreateClient();
        using var refused = await Execute(remoteClient, [MissingId]);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [Fact]
    public async Task Client_abort_cancels_the_Silver_activity_without_500_or_error_logging()
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture();
        var bronze = new WaitingBronzeStore(MissingId);
        await using var host = Host(roots, logs: logs, bronze: bronze);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var body = JsonSerializer.SerializeToUtf8Bytes(new { ingestionIds = new[] { MissingId } });
        var request = host.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route;
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = new MemoryStream(body);
        }, abort.Token);

        var observed = await bronze.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await abort.CancelAsync();
        var completed = await request.WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, completed.Response.StatusCode);
        Assert.Empty(logs.Entries);
    }

    [Fact]
    public async Task Development_openapi_documents_pipeline_contract()
    {
        using var roots = new Roots();
        await using var host = Host(roots);
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Token));
        var operation = document.RootElement.GetProperty("paths").GetProperty(Route).GetProperty("post");
        var statuses = operation.GetProperty("responses").EnumerateObject().Select(item => item.Name).ToHashSet();
        Assert.Contains("200", statuses);
        Assert.Contains("400", statuses);
        Assert.Contains("404", statuses);
        Assert.Contains("413", statuses);
        Assert.Contains("500", statuses);
        Assert.True(operation.GetProperty("requestBody").GetProperty("required").GetBoolean());
        Assert.Contains("case-sensitive ingestionIds", operation.GetProperty("description").GetString());
        Assert.Contains("publicationDisposition as published or replayed", operation.GetProperty("description").GetString());
        var activitySchema = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("PipelineActivity");
        Assert.True(activitySchema.GetProperty("properties").TryGetProperty("publicationDisposition", out _));
    }

    private static void AssertActivity(PipelineActivity activity, string id, string businessStatus)
    {
        Assert.Equal($"silver:{id}", activity.Name);
        Assert.Equal("silver", activity.Type);
        Assert.Equal("completed", activity.Status);
        Assert.Equal(id, activity.IngestionId);
        Assert.Equal(new SilverPipelineReference(id, "v1"), activity.SilverResultReference);
        Assert.Equal(businessStatus, activity.SilverBusinessStatus);
        Assert.Null(activity.FailureCode);
    }

    private static async Task AssertSanitizedFailure(
        HttpResponseMessage response, ErrorLogCapture logs, string activityType)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IOException", text);
        using var document = JsonDocument.Parse(text);
        var problem = document.RootElement;
        Assert.Equal("Internal Server Error", problem.GetProperty("title").GetString());
        Assert.Equal(500, problem.GetProperty("status").GetInt32());
        var traceId = problem.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(traceId));
        Assert.Equal(activityType, problem.GetProperty("activityType").GetString());

        var log = Assert.Single(logs.Entries);
        Assert.Equal("UnexpectedRequestFailure", log.EventId.Name);
        Assert.Equal(traceId, log.TraceId);
        Assert.Equal(activityType, log.ActivityType);
        Assert.Null(log.Exception);
        Assert.DoesNotContain("private", log.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IOException", log.Message);
    }

    private async Task<BronzeMetadata> Upload(HttpClient client, string payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/bronze/ingestions")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload))
        };
        request.Content.Headers.ContentType = new("application/octet-stream");
        request.Headers.Add("X-Invoice-Filename", "synthetic.json");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BronzeMetadata>(Token))!;
    }

    private static Task<HttpResponseMessage> Execute(HttpClient client, string[] ids) =>
        client.PostAsJsonAsync(Route, new { ingestionIds = ids }, Token);

    private static Task<HttpResponseMessage> SendBody(HttpClient client, string? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return client.SendAsync(request, Token);
    }

    private WebApplicationFactory<Program> Host(Roots roots, string environment = "Development",
        IPAddress? peer = null, ErrorLogCapture? logs = null, IBronzeStore? bronze = null,
        IGoldSnapshotStore? goldSnapshots = null, IGoldSilverSource? goldSilverSource = null,
        int? maxSilverBytes = null) => application.WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("Bronze:RootPath", roots.Bronze);
        builder.UseSetting("Silver:RootPath", roots.Silver);
        builder.UseSetting("Gold:RootPath", roots.Gold);
        if (maxSilverBytes is { } limit)
        {
            builder.UseSetting("Silver:MaxInputBytes", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new PeerStartupFilter(peer ?? IPAddress.Loopback));
            if (bronze is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IBronzeStore>(bronze));
            }

            if (goldSnapshots is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IGoldSnapshotStore>(goldSnapshots));
            }

            if (goldSilverSource is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IGoldSilverSource>(goldSilverSource));
            }
        });
        if (logs is not null)
        {
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        }
    });

    private sealed class Roots : IDisposable
    {
        private readonly BronzeTestDirectory _directory = new();
        internal string Bronze => Path.Combine(_directory.Root, "bronze");
        internal string Silver => Path.Combine(_directory.Root, "silver");
        internal string Gold => Path.Combine(_directory.Root, "gold");
        public void Dispose() => _directory.Dispose();
    }

    private sealed class PeerStartupFilter(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = peer;
                return following(context);
            });
            next(app);
        };
    }

    private sealed class CountingBronzeStore : IBronzeStore
    {
        public int Reads { get; private set; }
        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<BronzeContent?>(null);
        }

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult<BronzeMetadata?>(null);

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingBronzeStore(Exception failure) : IBronzeStore
    {
        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromException<BronzeContent?>(failure);

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromException<BronzeMetadata?>(failure);

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            Task.FromException<BronzePublication>(failure);
    }

    private sealed class ThrowingSnapshotStore(Exception failure) : IGoldSnapshotStore
    {
        public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken) =>
            Task.FromException<GoldSnapshot?>(failure);

        public Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.FromException<GoldPublication>(failure);
    }

    private sealed class FaultingSnapshotStore(IGoldSnapshotStore inner, bool commitBeforeFailure) : IGoldSnapshotStore
    {
        private bool _failed;
        public int PublishCalls { get; private set; }

        public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken) =>
            inner.ReadAsync(snapshotId, cancellationToken);

        public async Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken)
        {
            PublishCalls++;
            if (!_failed && !commitBeforeFailure)
            {
                _failed = true;
                throw new IOException("private publication failure");
            }

            var result = await inner.PublishAsync(snapshot, cancellationToken);
            if (!_failed && commitBeforeFailure)
            {
                _failed = true;
                throw new IOException("private response loss");
            }

            return result;
        }
    }

    private sealed class FailOnceBronzeStore(string root) : IBronzeStore
    {
        private readonly LocalBronzeStore _inner = new(root);
        private int _failed;
        public string? MissingOnceId { get; set; }

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken)
        {
            if (ingestionId == MissingOnceId && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                return Task.FromResult<BronzeContent?>(null);
            }

            return _inner.OpenContentAsync(ingestionId, cancellationToken);
        }

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            _inner.ReadMetadataAsync(ingestionId, cancellationToken);

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            _inner.PublishAsync(ingestionId, write, cancellationToken);
    }

    private sealed class MissingSilverSource : IGoldSilverSource
    {
        public Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken) =>
            Task.FromResult<GoldSource?>(null);
    }

    private sealed class OversizedGoldSource : IGoldSilverSource
    {
        public Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken) =>
            Task.FromResult<GoldSource?>(new(new(ingestionId, rulesVersion, new string('a', 64),
                new string('b', 64), "json"), new(GoldManifest.MaxSilverRows + 1, 0, 0,
                GoldManifest.MaxSilverRows + 1), [], [], null));
    }

    private sealed class WaitingBronzeStore(string id) : IBronzeStore
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult<BronzeContent?>(new(new BronzeMetadata(id, "synthetic.json", DateTimeOffset.UnixEpoch,
                "json", 2, Convert.ToHexStringLower(SHA256.HashData("[]"u8))), new WaitingStream(Started)));

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult<BronzeMetadata?>(null);

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class WaitingStream(TaskCompletionSource<CancellationToken> started) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
