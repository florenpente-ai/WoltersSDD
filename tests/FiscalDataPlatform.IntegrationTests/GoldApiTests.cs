using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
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

public sealed class GoldApiTests(WebApplicationFactory<Program> application) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "/api/gold/snapshots/v1";
    private static readonly string UnknownId = new('a', 64);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Both_fixtures_and_document_rejection_produce_traceable_totals_and_replay_after_restart()
    {
        using var roots = new Roots();
        await using var first = Host(roots);
        using var client = first.CreateClient();
        var files = new[]
        {
            ("invoices.csv", await Fixture("invoices.csv")),
            ("invoices.json", await Fixture("invoices.json")),
            ("malformed.json", "[{},"u8.ToArray())
        };
        var sources = new List<BronzeMetadata>();
        foreach (var (name, bytes) in files)
        {
            sources.Add(await UploadAndProcess(client, name, bytes,
                name == "malformed.json" ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created));
        }

        var upstreamBytes = new Dictionary<string, byte[]>();
        var unselected = Path.Combine(roots.Silver, sources[1].IngestionId, "v2.json");
        var unselectedBytes = JsonSerializer.SerializeToUtf8Bytes(
            new SilverResult(sources[1].IngestionId, "v2", sources[1].Sha256, "json", SilverResult.DocumentRejected,
                DocumentReason: "invalid_json_root"), JsonSerializerOptions.Web);
        await File.WriteAllBytesAsync(unselected, unselectedBytes, Token);
        upstreamBytes[unselected] = unselectedBytes;
        foreach (var source in sources)
        {
            var entry = Path.Combine(roots.Bronze, "committed", source.IngestionId);
            foreach (var path in new[] { Path.Combine(entry, "content.bin"), Path.Combine(entry, "metadata.json"), roots.SilverResult(source.IngestionId) })
            {
                upstreamBytes[path] = await File.ReadAllBytesAsync(path, Token);
            }
        }

        var ids = sources.Select(source => source.IngestionId).ToArray();
        using var created = await Generate(client, ids);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var summary = Assert.IsType<GoldSummary>(await created.Content.ReadFromJsonAsync<GoldSummary>(Token));
        var location = created.Headers.Location!.OriginalString;
        Assert.Equal($"{Route}/{summary.SnapshotId}", location);
        Assert.Equal(3, summary.SourceCount);
        Assert.Equal(summary, await client.GetFromJsonAsync<GoldSummary>(location, Token));
        var aggregates = await client.GetFromJsonAsync<JsonElement>(location + "/aggregates", Token);
        var quality = await client.GetFromJsonAsync<JsonElement>(location + "/quality", Token);
        Assert.Equal(summary.SnapshotId, aggregates.GetProperty("snapshotId").GetString());
        Assert.Equal(summary.SnapshotId, quality.GetProperty("snapshotId").GetString());
        var total = Assert.Single(aggregates.GetProperty("totalsByCurrency").EnumerateArray());
        Assert.Equal("EUR", total.GetProperty("currency").GetString());
        Assert.Equal(2, total.GetProperty("invoiceCount").GetInt32());
        Assert.Equal("150.00", total.GetProperty("netAmount").GetString());
        Assert.Equal("31.50", total.GetProperty("vatAmount").GetString());
        Assert.Equal("181.50", total.GetProperty("grossAmount").GetString());
        Assert.Equal("2026-01", Assert.Single(aggregates.GetProperty("byMonth").EnumerateArray()).GetProperty("month").GetString());
        Assert.Equal("21.00", Assert.Single(aggregates.GetProperty("byVatRate").EnumerateArray()).GetProperty("vatRate").GetString());
        Assert.Equal(2, aggregates.GetProperty("byCustomer").GetArrayLength());
        Assert.All(aggregates.GetProperty("byCustomerMonthVatRate").EnumerateArray(), row =>
            Assert.Equal(1, row.GetProperty("invoiceCount").GetInt32()));
        var statistics = Assert.IsType<GoldQuality>(quality.GetProperty("quality").Deserialize<GoldQuality>(JsonSerializerOptions.Web));
        Assert.Equal(new GoldSourceCounts(3, 2, 1), statistics.Sources);
        Assert.Equal(new SilverCounts(10, 4, 2, 4), statistics.SilverRows);
        Assert.Equal(new GoldDecisionCounts(2, 2, 0, 0), statistics.GoldDecisions);
        Assert.Equal(new GoldReasonCount("invalid_json_syntax", 1), Assert.Single(statistics.DocumentRejectionReasons));
        Assert.Equal(new[] { new GoldReasonCount("invalid_record_shape", 2), new GoldReasonCount("total_mismatch", 2) },
            statistics.RowRejectionReasons);
        Assert.False(quality.TryGetProperty("lineage", out _));
        Assert.DoesNotContain("DEMO-1003", aggregates.GetRawText() + quality.GetRawText());

        var artifact = roots.GoldSnapshot(summary.SnapshotId);
        var snapshotBytes = await File.ReadAllBytesAsync(artifact, Token);
        using var persisted = JsonDocument.Parse(snapshotBytes);
        foreach (var reference in persisted.RootElement.GetProperty("sources").EnumerateArray())
        {
            var source = Assert.Single(sources, item => item.IngestionId == reference.GetProperty("ingestionId").GetString());
            Assert.Equal(source.Sha256, reference.GetProperty("sourceSha256").GetString());
            Assert.Equal("v1", reference.GetProperty("rulesVersion").GetString());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(upstreamBytes[roots.SilverResult(source.IngestionId)])),
                reference.GetProperty("resultSha256").GetString());
        }

        var expectedRepresentative = sources.Take(2).Select(item => item.IngestionId).Min(StringComparer.Ordinal);
        var lineage = persisted.RootElement.GetProperty("lineage").EnumerateArray().ToArray();
        Assert.Equal(4, lineage.Length);
        foreach (var item in lineage)
        {
            var reference = item.GetProperty("source");
            var id = reference.GetProperty("ingestionId").GetString()!;
            var result = JsonSerializer.Deserialize<SilverResult>(upstreamBytes[roots.SilverResult(id)], JsonSerializerOptions.Web)!;
            var ordinal = reference.GetProperty("sourceOrdinal").GetInt32();
            Assert.Contains(result.Accepted!, accepted => accepted.SourceOrdinal == ordinal);
            if (item.GetProperty("decision").GetString() == "duplicate")
            {
                var representative = item.GetProperty("groupReference");
                Assert.Equal(expectedRepresentative, representative.GetProperty("ingestionId").GetString());
                Assert.Equal(ordinal, representative.GetProperty("sourceOrdinal").GetInt32());
            }
        }

        await first.DisposeAsync();
        await using var restarted = Host(roots);
        using var next = restarted.CreateClient();
        using var replay = await Generate(next, ids.Reverse().ToArray());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(location, replay.Headers.Location?.OriginalString);
        Assert.Equal(summary, await replay.Content.ReadFromJsonAsync<GoldSummary>(Token));
        Assert.Equal(snapshotBytes, await File.ReadAllBytesAsync(artifact, Token));
        foreach (var (path, bytes) in upstreamBytes)
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, Token));
        }
    }

    [Fact]
    public async Task Zero_net_serializes_as_null_and_OpenAPI_describes_the_dashboard_contract()
    {
        using var roots = new Roots();
        await using var host = Host(roots);
        using var client = host.CreateClient();
        var source = await UploadAndProcess(client, "zero.json",
            """[{"invoiceId":"zero","customerId":"synthetic","issuedOn":"2026-01-01","currency":"EUR","netAmount":0,"taxAmount":0.12,"totalAmount":0.12}]"""u8.ToArray(),
            HttpStatusCode.Created);
        using var generated = await Generate(client, [source.IngestionId]);
        Assert.Equal(HttpStatusCode.Created, generated.StatusCode);
        var result = await client.GetFromJsonAsync<JsonElement>(generated.Headers.Location!.OriginalString + "/aggregates", Token);
        var rate = Assert.Single(result.GetProperty("byVatRate").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, rate.GetProperty("vatRate").ValueKind);
        Assert.Equal("0.12", rate.GetProperty("vatAmount").GetString());
        Assert.Equal(JsonValueKind.Null, Assert.Single(result.GetProperty("byCustomerMonthVatRate").EnumerateArray()).GetProperty("vatRate").ValueKind);
        Assert.False(Assert.Single(result.GetProperty("totalsByCurrency").EnumerateArray()).TryGetProperty("vatRate", out _));

        var openApi = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json", Token);
        var paths = openApi.GetProperty("paths");
        var post = paths.GetProperty(Route).GetProperty("post");
        Assert.True(post.GetProperty("requestBody").GetProperty("required").GetBoolean());
        Assert.True(post.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _));
        foreach (var status in new[] { "200", "201", "400", "404", "413", "500" })
        {
            Assert.True(post.GetProperty("responses").TryGetProperty(status, out _));
        }

        foreach (var suffix in new[] { "", "/aggregates", "/quality" })
        {
            Assert.True(paths.GetProperty(Route + "/{snapshotId}" + suffix).GetProperty("get")
                .GetProperty("responses").TryGetProperty("200", out _));
        }
    }

    [Fact]
    public async Task Rejects_invalid_manifests_before_storage_and_distinguishes_missing_and_excessive_work()
    {
        using var roots = new Roots();
        var source = new TestSource();
        await using var host = Host(roots, source: source);
        using var client = host.CreateClient();
        foreach (var value in new[] { "[]", "{}", "{", """{"silverRulesVersion":"v1","ingestionIds":[null]}""" })
        {
            using var invalid = await client.PostAsync(Route, new StringContent(value, Encoding.UTF8, "application/json"), Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using var repeated = await Generate(client, [UnknownId, UnknownId]);
        using var unsupported = await Generate(client, [UnknownId], "v2");
        using var malformedId = await client.GetAsync(Route + "/invalid/quality", Token);
        using var excessiveSources = await Generate(client, Enumerable.Repeat(UnknownId, GoldManifest.MaxSources + 1).ToArray());
        using var excessivePost = await client.PostAsync(Route,
            new StringContent(new string(' ', GoldManifest.MaxRequestBytes + 1), Encoding.UTF8, "application/json"), Token);
        var excessiveStream = await host.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route;
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(new byte[GoldManifest.MaxRequestBytes + 1]);
        }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformedId.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, excessiveSources.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, excessivePost.StatusCode);
        Assert.Equal(413, excessiveStream.Response.StatusCode);
        Assert.Equal(0, source.Reads);

        using var wrongRoute = await client.GetAsync($"/api/gold/snapshots/v2/{UnknownId}", Token);
        using var absent = await client.GetAsync(Route + "/" + UnknownId, Token);
        using var missing = await Generate(client, [UnknownId]);
        Assert.Equal(HttpStatusCode.NotFound, wrongRoute.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("silver_result_not_found", (await missing.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());
        Assert.Equal(1, source.Reads);
        Assert.False(Directory.Exists(roots.Gold));
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/plain")]
    public async Task Oversized_chunked_requests_return_413_before_reading_Silver(string contentType)
    {
        using var roots = new Roots();
        var source = new TestSource();
        await using var host = Host(roots, source: source);
        host.UseKestrel(0);
        using var client = host.CreateClient();
        var manifest = JsonSerializer.Serialize(new { silverRulesVersion = "v1", ingestionIds = new[] { UnknownId } });
        using var request = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Version = HttpVersion.Version11,
            Content = new StringContent(manifest.PadRight(GoldManifest.MaxRequestBytes + 1), Encoding.UTF8, contentType)
        };
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, source.Reads);
        Assert.False(Directory.Exists(roots.Gold));
    }

    [Theory]
    [InlineData("csv", null, "unrecognized_column")]
    [InlineData("json", "invalid_csv_header", null)]
    [InlineData("csv", "invalid_json_syntax", null)]
    public async Task Inconsistent_persisted_Silver_results_return_sanitized_errors_without_publication(
        string format, string? documentReason, string? header)
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture();
        await using var host = Host(roots, logs: logs);
        using var client = host.CreateClient();
        var source = new Infrastructure.Silver.LocalSilverStore(roots.Silver, roots.Bronze);
        var result = documentReason is null
            ? new SilverResult(UnknownId, "v1", UnknownId, format, SilverResult.Completed,
                new(0, 0, 0, 0), [], [], [], CsvHeader: [header!])
            : new SilverResult(UnknownId, "v1", UnknownId, format, SilverResult.DocumentRejected, DocumentReason: documentReason);
        await source.PublishAsync(result, Token);
        var silverPath = roots.SilverResult(UnknownId);
        var silverBytes = await File.ReadAllBytesAsync(silverPath, Token);

        using var response = await Generate(client, [UnknownId]);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("Internal Server Error", problem.GetProperty("title").GetString());
        var error = Assert.Single(logs.Entries, entry => entry.EventId.Name == "UnexpectedRequestFailure");
        Assert.Equal(error.TraceId, problem.GetProperty("traceId").GetString());
        Assert.Null(error.Exception);
        foreach (var value in new[] { UnknownId, roots.Silver, documentReason ?? header! })
        {
            Assert.DoesNotContain(value, problem.GetRawText());
            Assert.DoesNotContain(value, error.Message);
        }

        var snapshotId = GoldManifest.Create("v1", "v1", [UnknownId]).SnapshotId;
        using var missing = await client.GetAsync(Route + "/" + snapshotId, Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.False(Directory.Exists(roots.Gold));
        Assert.Equal(silverBytes, await File.ReadAllBytesAsync(silverPath, Token));
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "192.0.2.1")]
    public async Task Denied_requests_cannot_reach_storage(string environment, string peer)
    {
        using var roots = new Roots();
        var source = new TestSource();
        await File.WriteAllTextAsync(roots.Gold, "obstructed", Token);
        await using var host = Host(roots, environment, IPAddress.Parse(peer), source: source);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        using var post = await Generate(client, [UnknownId]);
        using var malformed = await client.PostAsync(Route, new StringContent("malformed"), Token);
        using var get = await client.GetAsync(Route + "/" + UnknownId + "/quality", Token);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(0, source.Reads);
    }

    [Fact]
    public async Task Storage_faults_are_correlated_and_logs_traces_and_metric_tags_omit_private_values()
    {
        using var roots = new Roots();
        const string privateValue = "synthetic-private-invoice";
        const string query = "synthetic-private-query";
        var logs = new ErrorLogCapture(LogLevel.Information);
        var tags = new ConcurrentQueue<string>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = activitySource => activitySource.Name == "FiscalDataPlatform.Gold",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                foreach (var tag in activity.TagObjects)
                {
                    tags.Enqueue(tag.ToString());
                }
            }
        };
        ActivitySource.AddActivityListener(activities);
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "FiscalDataPlatform.Gold")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((_, _, measurementTags, _) =>
        {
            foreach (var tag in measurementTags)
            {
                tags.Enqueue(tag.ToString());
            }
        });
        metrics.Start();

        var source = new TestSource((_, _) => throw new IOException(privateValue + roots.Silver));
        await using var host = Host(roots, logs: logs, source: source);
        using var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(Route + "?private=" + query,
            new { silverRulesVersion = "v1", ingestionIds = new[] { UnknownId } }, Token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var error = Assert.Single(logs.Entries, entry => entry.EventId.Name == "UnexpectedRequestFailure");
        Assert.Equal(problem.GetProperty("traceId").GetString(), error.TraceId);
        Assert.Null(error.Exception);
        Assert.Contains("[gold.outcome, error]", tags);
        Assert.Contains("[outcome, error]", tags);
        foreach (var secret in new[] { privateValue, query, UnknownId, roots.Silver, roots.Gold })
        {
            Assert.DoesNotContain(secret, problem.GetRawText());
            Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal)
                || entry.Properties.Any(item => item.Value?.ToString()?.Contains(secret, StringComparison.Ordinal) == true));
            Assert.DoesNotContain(tags, tag => tag.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Client_abort_cancels_the_Silver_read_without_a_snapshot_or_unexpected_error()
    {
        using var roots = new Roots();
        var logs = new ErrorLogCapture();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TestSource(async (_, cancellationToken) =>
        {
            started.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return null;
        });
        await using var host = Host(roots, logs: logs, source: source);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var request = host.Server.SendAsync(context =>
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { silverRulesVersion = "v1", ingestionIds = new[] { UnknownId } });
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route;
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = new MemoryStream(body);
        }, abort.Token);
        var observed = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await abort.CancelAsync();
        var completed = await request.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(499, completed.Response.StatusCode);
        Assert.Empty(logs.Entries);
        Assert.False(Directory.Exists(roots.Gold));

        using var retry = Host(roots);
        using var client = retry.CreateClient();
        var upstream = new Infrastructure.Silver.LocalSilverStore(roots.Silver, roots.Bronze);
        await upstream.PublishAsync(new(UnknownId, "v1", UnknownId, "json", SilverResult.Completed, new(0, 0, 0, 0), [], [], []), Token);
        using var recovered = await Generate(client, [UnknownId]);
        Assert.Equal(HttpStatusCode.Created, recovered.StatusCode);
    }

    private WebApplicationFactory<Program> Host(Roots roots, string environment = "Development", IPAddress? peer = null,
        ErrorLogCapture? logs = null, TestSource? source = null) =>
        application.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Bronze:RootPath", roots.Bronze);
            builder.UseSetting("Silver:RootPath", roots.Silver);
            builder.UseSetting("Gold:RootPath", roots.Gold);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new PeerStartupFilter(peer ?? IPAddress.Loopback));
                if (source is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IGoldSilverSource>(source));
                }
            });
            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    private static Task<byte[]> Fixture(string name) =>
        File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "samples", "bronze", name), Token);

    private static Task<HttpResponseMessage> Generate(HttpClient client, string[] ids, string version = "v1") =>
        client.PostAsJsonAsync(Route, new { silverRulesVersion = version, ingestionIds = ids }, Token);

    private static async Task<BronzeMetadata> UploadAndProcess(HttpClient client, string filename, byte[] bytes, HttpStatusCode status)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/bronze/ingestions") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Invoice-Filename", filename);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var metadata = Assert.IsType<BronzeMetadata>(await response.Content.ReadFromJsonAsync<BronzeMetadata>(Token));
        using var processed = await client.PostAsync($"/api/silver/ingestions/{metadata.IngestionId}/processing/v1", null, Token);
        Assert.Equal(status, processed.StatusCode);
        return metadata;
    }

    private sealed class Roots : IDisposable
    {
        private readonly BronzeTestDirectory _directory = new();
        internal string Bronze => Path.Combine(_directory.Root, "bronze");
        internal string Silver => Path.Combine(_directory.Root, "silver");
        internal string Gold => Path.Combine(_directory.Root, "gold");
        internal string SilverResult(string id) => Path.Combine(Silver, id, "v1.json");
        internal string GoldSnapshot(string id) => Path.Combine(Gold, "v1", id + ".json");

        public Roots() => Directory.CreateDirectory(_directory.Root);

        public void Dispose() => _directory.Dispose();
    }

    private sealed class TestSource(Func<string, CancellationToken, Task<GoldSource?>>? read = null) : IGoldSilverSource
    {
        internal int Reads { get; private set; }

        public Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken)
        {
            Reads++;
            return read?.Invoke(ingestionId, cancellationToken) ?? Task.FromResult<GoldSource?>(null);
        }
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
}
