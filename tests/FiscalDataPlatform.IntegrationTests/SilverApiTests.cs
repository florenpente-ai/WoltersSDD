using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Silver;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class SilverApiTests(WebApplicationFactory<Program> application) : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly string UnknownId = new('a', 64);
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task Processes_existing_samples_and_replays_after_restart_without_changing_Bronze(string format)
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var first = Host(bronze, silver);
        using var client = first.CreateClient();
        var filename = "invoices." + format;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "samples", "bronze", filename), TestToken);
        var source = await Upload(client, filename, bytes);
        var route = Route(source.IngestionId);
        var bronzeEntry = Path.Combine(bronze.Root, "committed", source.IngestionId);
        var originalSidecar = await File.ReadAllBytesAsync(Path.Combine(bronzeEntry, "metadata.json"), TestToken);

        using var created = await client.PostAsync(route, null, TestToken);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(route, created.Headers.Location?.OriginalString);
        var summary = await created.Content.ReadFromJsonAsync<JsonElement>(TestToken);
        Assert.Equal(source.IngestionId, summary.GetProperty("ingestionId").GetString());
        Assert.False(summary.TryGetProperty("accepted", out _));
        var result = Assert.IsType<SilverResult>(await client.GetFromJsonAsync<SilverResult>(route, TestToken));
        Assert.Equal(source.Sha256, result.SourceSha256);
        Assert.Equal(format, result.SourceFormat);
        Assert.Equal("v1", result.RulesVersion);
        Assert.Equal(new SilverCounts(5, 2, 1, 2), result.Counts);
        Assert.Equal([1, 2], result.Accepted!.Select(item => item.SourceOrdinal));
        Assert.Equal(new SilverDuplicate(3, 1), Assert.Single(result.Duplicates!));
        Assert.Equal([4, 5], result.Rejected!.Select(item => item.SourceOrdinal));
        Assert.Equal("total_mismatch", Assert.Single(result.Rejected![0].Reasons).Code);
        Assert.Equal("invalid_record_shape", Assert.Single(result.Rejected[1].Reasons).Code);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(bronzeEntry, "content.bin"), TestToken));
        Assert.Equal(originalSidecar, await File.ReadAllBytesAsync(Path.Combine(bronzeEntry, "metadata.json"), TestToken));
        var publishedPath = Path.Combine(silver.Root, source.IngestionId, "v1.json");
        var publishedBytes = await File.ReadAllBytesAsync(publishedPath, TestToken);
        await first.DisposeAsync();

        await using var reopened = Host(bronze, silver);
        using var otherClient = reopened.CreateClient();
        using var repeat = await otherClient.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(route, repeat.Headers.Location?.OriginalString);
        Assert.Equal(await created.Content.ReadAsStringAsync(TestToken), await repeat.Content.ReadAsStringAsync(TestToken));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(publishedPath, TestToken));
        Assert.Equal(result.Counts, (await otherClient.GetFromJsonAsync<SilverResult>(route, TestToken))!.Counts);

        var separate = await Upload(otherClient, filename, bytes);
        using var separateRun = await otherClient.PostAsync(Route(separate.IngestionId), null, TestToken);
        Assert.Equal(HttpStatusCode.Created, separateRun.StatusCode);
        Assert.Equal(result.Counts,
            (await otherClient.GetFromJsonAsync<SilverResult>(Route(separate.IngestionId), TestToken))!.Counts);
    }

    [Fact]
    public async Task An_unrecoverable_document_is_retrievable_without_provisional_results()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var host = Host(bronze, silver);
        using var client = host.CreateClient();
        var source = await Upload(client, "broken.json", "[{}, "u8.ToArray());
        var route = Route(source.IngestionId);
        using var rejected = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(route, rejected.Headers.Location?.OriginalString);
        Assert.Equal("invalid_document", (await rejected.Content.ReadFromJsonAsync<JsonElement>(TestToken)).GetProperty("code").GetString());
        var result = await client.GetFromJsonAsync<JsonElement>(route, TestToken);
        Assert.Equal("document_rejected", result.GetProperty("status").GetString());
        Assert.Equal("invalid_json_syntax", result.GetProperty("documentReason").GetString());
        Assert.False(result.TryGetProperty("counts", out _));
        Assert.False(result.TryGetProperty("accepted", out _));
        Assert.False(result.TryGetProperty("duplicates", out _));
        Assert.False(result.TryGetProperty("rejected", out _));
        using var replay = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        Assert.Equal(route, replay.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Integrity_failures_maintain_the_historical_result_and_never_publish_changed_input()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var host = Host(bronze, silver);
        using var client = host.CreateClient();
        var source = await Upload(client, "invoices.json", "[]"u8.ToArray());
        var route = Route(source.IngestionId);
        var bronzeEntry = Path.Combine(bronze.Root, "committed", source.IngestionId);
        var sourceFile = Path.Combine(bronzeEntry, "content.bin");
        using var first = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var originalResult = await client.GetStringAsync(route, TestToken);
        var changed = "{}"u8.ToArray();
        await File.WriteAllBytesAsync(sourceFile, changed, TestToken);
        using var mismatch = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal("bronze_integrity_mismatch",
            (await mismatch.Content.ReadFromJsonAsync<JsonElement>(TestToken)).GetProperty("code").GetString());

        // Simulate out-of-band replacement of both Bronze artifacts.
        var sidecarPath = Path.Combine(bronzeEntry, "metadata.json");
        var sidecar = JsonNode.Parse(await File.ReadAllTextAsync(sidecarPath, TestToken))!;
        sidecar["Metadata"]!["Sha256"] = Convert.ToHexStringLower(SHA256.HashData(changed));
        await File.WriteAllTextAsync(sidecarPath, sidecar.ToJsonString(), TestToken);
        using var conflict = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, conflict.StatusCode);
        Assert.Equal(originalResult, await client.GetStringAsync(route, TestToken));
    }

    [Fact]
    public async Task Bounds_validation_and_absence_have_distinct_HTTP_results()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var host = Host(bronze, silver, maxBytes: 16, maxRecords: 1);
        using var client = host.CreateClient();
        var tooLarge = await Upload(client, "big.json", Encoding.UTF8.GetBytes(new string(' ', 17)));
        var tooMany = await Upload(client, "rows.json", "[{},{}]"u8.ToArray());
        foreach (var source in new[] { tooLarge, tooMany })
        {
            using var refused = await client.PostAsync(Route(source.IngestionId), null, TestToken);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
            using var result = await client.GetAsync(Route(source.IngestionId), TestToken);
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        }

        using var missing = await client.PostAsync(Route(UnknownId), null, TestToken);
        using var malformed = await client.PostAsync(Route("invalid"), null, TestToken);
        using var otherVersion = await client.GetAsync(Route(UnknownId, "v2"), TestToken);
        using var body = new StringContent("{}");
        using var withBody = await client.PostAsync(Route(UnknownId), body, TestToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherVersion.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withBody.StatusCode);
        Directory.CreateDirectory(Path.Combine(bronze.Root, "staging", UnknownId));
        using var staged = await client.PostAsync(Route(UnknownId), null, TestToken);
        Assert.Equal(HttpStatusCode.NotFound, staged.StatusCode);
        Assert.False(Directory.Exists(silver.Root));
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "192.0.2.1")]
    public async Task Calls_outside_Development_loopback_cannot_reach_storage(string environment, string peer)
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await File.WriteAllTextAsync(bronze.Root, "not a directory", TestToken);
        await File.WriteAllTextAsync(silver.Root, "not a directory", TestToken);
        await using var host = Host(bronze, silver, environment: environment, peer: IPAddress.Parse(peer));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        using var post = await client.PostAsync(Route(UnknownId), null, TestToken);
        using var get = await client.GetAsync(Route(UnknownId), TestToken);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [Fact]
    public async Task Concurrent_triggers_return_one_publication_and_the_same_summary()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var host = Host(bronze, silver);
        using var client = host.CreateClient();
        var source = await Upload(client, "invoices.json", "[]"u8.ToArray());
        var route = Route(source.IngestionId);
        var requests = Enumerable.Range(0, 6).Select(async _ =>
        {
            using var response = await client.PostAsync(route, null, TestToken);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(TestToken));
        });
        var replies = await Task.WhenAll(requests);

        var winner = Assert.Single(replies, reply => reply.StatusCode == HttpStatusCode.Created);
        Assert.Equal(5, replies.Count(reply => reply.StatusCode == HttpStatusCode.OK));
        Assert.All(replies, reply => Assert.Equal(winner.Item2, reply.Item2));
        Assert.Single(Directory.GetFiles(Path.Combine(silver.Root, source.IngestionId)));
    }

    [Fact]
    public async Task A_storage_fault_returns_safe_diagnostics_and_can_be_retried()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        var logs = new ErrorLogCapture(LogLevel.Information);
        await using var host = Host(bronze, silver, logs: logs);
        using var client = host.CreateClient();
        const string privateValue = "synthetic-private-invoice";
        const string privateName = "synthetic-private-file.json";
        const string privateQuery = "synthetic-private-query";
        var source = await Upload(client, privateName, Encoding.UTF8.GetBytes($$"""[{"invoiceId":"{{privateValue}}"}]"""));
        var route = Route(source.IngestionId);
        var bronzeFile = Path.Combine(bronze.Root, "committed", source.IngestionId, "content.bin");
        var bytes = await File.ReadAllBytesAsync(bronzeFile, TestToken);
        File.Delete(bronzeFile);
        using var incomplete = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.InternalServerError, incomplete.StatusCode);
        await File.WriteAllBytesAsync(bronzeFile, bytes, TestToken);
        await File.WriteAllTextAsync(silver.Root, "obstructed result root", TestToken);
        using var response = await client.PostAsync(route + "?private=" + privateQuery, null, TestToken);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestToken);
        var log = Assert.Single(logs.Entries, entry => entry.EventId.Name == "UnexpectedRequestFailure"
            && entry.TraceId == problem.GetProperty("traceId").GetString());
        Assert.Null(log.Exception);
        foreach (var secret in new[] { privateValue, privateName, privateQuery, bronze.Root, silver.Root })
        {
            Assert.DoesNotContain(secret, problem.GetRawText());
            Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Entries, entry => entry.Properties.Any(pair =>
                pair.Value?.ToString()?.Contains(secret, StringComparison.Ordinal) == true));
        }

        File.Delete(silver.Root);
        using var missing = await client.GetAsync(route, TestToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var retry = await client.PostAsync(route, null, TestToken);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task An_aborted_processing_request_cancels_the_Bronze_read()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        var logs = new ErrorLogCapture();
        using var source = new WaitingBronze();
        await using var initial = Host(bronze, silver, logs: logs);
        await using var host = initial.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IBronzeStore>(source))));
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var request = host.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route(UnknownId);
        }, abort.Token);

        var observed = await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        await abort.CancelAsync();
        var completed = await request.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(499, completed.Response.StatusCode);
        Assert.Empty(logs.Entries);
        Assert.False(Directory.Exists(silver.Root));
    }

    private WebApplicationFactory<Program> Host(BronzeTestDirectory bronze, BronzeTestDirectory silver,
        string environment = "Development", IPAddress? peer = null, int maxBytes = SilverProcessor.DefaultMaxInputBytes,
        int maxRecords = SilverProcessor.DefaultMaxRecords, ErrorLogCapture? logs = null) =>
        application.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Bronze:RootPath", bronze.Root);
            builder.UseSetting("Silver:RootPath", silver.Root);
            builder.UseSetting("Silver:MaxInputBytes", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Silver:MaxRecords", maxRecords.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new PeerStartupFilter(peer ?? IPAddress.Loopback)));
            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    private static string Route(string ingestionId, string version = "v1") =>
        $"/api/silver/ingestions/{ingestionId}/processing/{version}";

    private static async Task<BronzeMetadata> Upload(HttpClient client, string filename, byte[] bytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/bronze/ingestions") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Invoice-Filename", filename);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var result = await client.SendAsync(request, TestToken);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        return Assert.IsType<BronzeMetadata>(await result.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken));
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

    private sealed class WaitingBronze : MemoryStream, IBronzeStore
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult<BronzeContent?>(new(new BronzeMetadata(ingestionId, "sample.json", DateTimeOffset.UtcNow,
                "json", 2, new string('b', 64)), this));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
