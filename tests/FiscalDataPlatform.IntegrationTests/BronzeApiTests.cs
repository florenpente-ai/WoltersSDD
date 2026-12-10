using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class BronzeApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "/api/bronze/ingestions";
    private const string Binary = "application/octet-stream";
    private readonly WebApplicationFactory<Program> _factory;
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public BronzeApiTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Theory]
    [InlineData("invoices.CSV", "invoices.CSV", "csv", "\uFEFFid,total\r\n1,-1\r\n1,-1\r\n ")]
    [InlineData("facturas%20ni%C3%B1o.json", "facturas ni\u00F1o.json", "json", "[{\"id\":1},{\"id\":1}, BROKEN ")]
    [InlineData("empty.json", "empty.json", "json", "")]
    public async Task Upload_and_restart_allow_metadata_and_byte_exact_retrieval(
        string headerName, string fileName, string format, string data)
    {
        using var directory = new BronzeTestDirectory();
        await using var first = Host(directory.Root);
        using var client = first.CreateClient();
        var key = Guid.NewGuid().ToString();
        var bytes = Encoding.UTF8.GetBytes(data);
        using var request = Upload(key, headerName, new ByteArrayContent(bytes));

        using var response = await client.SendAsync(request, TestToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var metadata = Assert.IsType<BronzeMetadata>(await response.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken));
        Assert.Equal(fileName, metadata.OriginalFileName);
        Assert.Equal(format, metadata.Format);
        Assert.Equal(bytes.Length, metadata.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), metadata.Sha256);
        var location = Assert.IsType<Uri>(response.Headers.Location).ToString();
        Assert.Equal($"{Route}/{metadata.IngestionId}", location);

        await first.DisposeAsync();
        await using var restarted = Host(directory.Root);
        using var nextClient = restarted.CreateClient();
        Assert.Equal(metadata, await nextClient.GetFromJsonAsync<BronzeMetadata>(location, TestToken));
        using var raw = await nextClient.GetAsync(location + "/content", TestToken);
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Equal(bytes.Length, raw.Content.Headers.ContentLength);
        Assert.Equal(Binary, raw.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", raw.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal($"{metadata.IngestionId}.{format}", raw.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(bytes, await raw.Content.ReadAsByteArrayAsync(TestToken));
    }

    [Fact]
    public async Task Reusing_key_replays_identical_upload_and_conflicts_with_different_content()
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        var key = Guid.NewGuid().ToString();

        using var first = await SendUpload(client, key, "invoices.csv", [1]);
        using var replay = await SendUpload(client, key, "invoices.csv", [1]);
        using var conflict = await SendUpload(client, key, "invoices.csv", [2]);
        using var renamed = await SendUpload(client, key, "renamed.csv", [1]);
        using var separate = await SendUpload(client, Guid.NewGuid().ToString(), "invoices.csv", [1]);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.Created, separate.StatusCode);
        Assert.NotEqual(first.Headers.Location, separate.Headers.Location);
        var original = await first.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken);
        Assert.Equal(original, await replay.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken));
        Assert.Equal(original, await client.GetFromJsonAsync<BronzeMetadata>(first.Headers.Location, TestToken));
        Assert.Equal(new byte[] { 1 }, await client.GetByteArrayAsync(first.Headers.Location + "/content", TestToken));
    }

    [Fact]
    public async Task Download_streams_same_size_bytes_and_leaves_checksum_verification_to_the_consumer()
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        byte[] original = [1, 2, 3];
        using var upload = await SendUpload(client, Guid.NewGuid().ToString(), "sample.csv", original);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var metadata = Assert.IsType<BronzeMetadata>(await upload.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original)), metadata.Sha256);

        byte[] changed = [4, 5, 6];
        await File.WriteAllBytesAsync(
            Path.Combine(directory.Root, "committed", metadata.IngestionId, "content.bin"), changed, TestToken);

        Assert.Equal(metadata, await client.GetFromJsonAsync<BronzeMetadata>(upload.Headers.Location, TestToken));
        using var download = await client.GetAsync($"{upload.Headers.Location}/content", TestToken);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        var bytes = await download.Content.ReadAsByteArrayAsync(TestToken);
        Assert.Equal(changed, bytes);
        Assert.NotEqual(metadata.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
    }

    [Theory]
    [InlineData("%2e%2e%2fother.csv", Binary, null, 400)]
    [InlineData("dir%5Cother.csv", Binary, null, 400)]
    [InlineData("C%3Aother.csv", Binary, null, 400)]
    [InlineData("a%00.csv", Binary, null, 400)]
    [InlineData("a%FF.csv", Binary, null, 400)]
    [InlineData("a%2.csv", Binary, null, 400)]
    [InlineData(null, Binary, null, 400)]
    [InlineData("a.txt", Binary, null, 415)]
    [InlineData("a", Binary, null, 415)]
    [InlineData("a.csv", "text/csv", null, 415)]
    [InlineData("a.csv", Binary, "gzip", 415)]
    public async Task Rejected_uploads_do_not_touch_storage(string? name, string mediaType, string? coding, int status)
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        using var request = Upload(Guid.NewGuid().ToString(), name, new ByteArrayContent([1]));
        request.Content!.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        if (coding is not null)
        {
            request.Content.Headers.ContentEncoding.Add(coding);
        }

        using var response = await client.SendAsync(request, TestToken);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.False(Directory.Exists(directory.Root));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("not-a-guid", false)]
    [InlineData("00000000-0000-1000-8000-000000000000", false)]
    [InlineData("00000000-0000-4000-0000-000000000000", false)]
    [InlineData("00000000-0000-4000-8000-000000000000", true)]
    public async Task Invalid_or_repeated_header_fields_fail_before_storage(string? key, bool repeat)
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        using var request = Upload(key, "a.csv", new ByteArrayContent([1]));
        if (repeat)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            request.Headers.Add("X-Invoice-Filename", "another.csv");
        }

        using var response = await client.SendAsync(request, TestToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(Directory.Exists(directory.Root));
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "192.0.2.1")]
    public async Task Bronze_routes_are_inaccessible_outside_local_development(string environment, string peer)
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root, environment: environment, peer: IPAddress.Parse(peer));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "127.0.0.1");
        using var upload = await SendUpload(client, Guid.NewGuid().ToString(), "a.csv", [1]);
        var id = new string('a', 64);
        using var metadata = await client.GetAsync($"{Route}/{id}", TestToken);
        using var content = await client.GetAsync($"{Route}/{id}/content", TestToken);

        Assert.Equal(HttpStatusCode.NotFound, upload.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, content.StatusCode);
        Assert.False(Directory.Exists(directory.Root));
    }

    [Fact]
    public async Task Malformed_ids_are_rejected_and_unknown_ids_return_not_found()
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        foreach (var suffix in new[] { "", "/content" })
        {
            using var invalid = await client.GetAsync($"{Route}/..%5Cescape{suffix}", TestToken);
            using var unknown = await client.GetAsync($"{Route}/{new string('a', 64)}{suffix}", TestToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        Assert.False(Directory.Exists(directory.Root));
    }

    [Fact]
    public async Task Declared_and_streamed_oversize_uploads_leave_no_entry()
    {
        using var directory = new BronzeTestDirectory();
        await using var factory = Host(directory.Root);
        using var client = factory.CreateClient();
        var key = Guid.NewGuid().ToString();
        using var declared = await SendUpload(client, key, "a.csv", new byte[1025]);
        using var body = new MemoryStream(new byte[1025]);
        var unknown = await factory.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route;
            context.Request.ContentType = Binary;
            context.Request.Headers["X-Invoice-Filename"] = "a.csv";
            context.Request.Headers["Idempotency-Key"] = key;
            context.Request.Body = body;
        }, TestToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal(413, unknown.Response.StatusCode);
        Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "committed")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "staging")));
        using var exact = await SendUpload(client, key, "a.csv", new byte[1024]);
        Assert.Equal(HttpStatusCode.Created, exact.StatusCode);
        Assert.Equal(1024, (await exact.Content.ReadFromJsonAsync<BronzeMetadata>(TestToken))!.SizeBytes);
    }

    [Fact]
    public async Task Aborted_request_cancels_streaming_and_leaves_no_committed_data()
    {
        using var directory = new BronzeTestDirectory();
        var logs = new ErrorLogCapture();
        await using var factory = Host(directory.Root, logs: logs);
        using var clientAbort = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var body = new WaitingStream();
        var key = Guid.NewGuid().ToString();
        var request = factory.Server.SendAsync(context =>
        {
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = Route;
            context.Request.ContentType = Binary;
            context.Request.Headers["X-Invoice-Filename"] = "a.csv";
            context.Request.Headers["Idempotency-Key"] = key;
            context.Request.Body = body;
        }, clientAbort.Token);

        var observed = await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        await clientAbort.CancelAsync();
        var completed = await request.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(499, completed.Response.StatusCode);
        Assert.Empty(logs.Entries);
        Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "committed")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "staging")));
        using var client = factory.CreateClient();
        using var retry = await SendUpload(client, key, "a.csv", [1]);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task Informational_host_logging_keeps_request_diagnostics_without_sensitive_values()
    {
        using var directory = new BronzeTestDirectory();
        var logs = new ErrorLogCapture(LogLevel.Information);
        await using var factory = Host(directory.Root, logs: logs).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics", "Information");
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Information));
        });
        using var client = factory.CreateClient();
        const string filename = "synthetic-private-log.csv";
        const string credential = "synthetic-private-token";
        const string payload = "synthetic-private-body";
        var key = Guid.NewGuid().ToString();
        var route = $"{Route}?fileName={filename}&idempotencyKey={key}&credential={credential}";
        using var first = Upload(key, filename, new ByteArrayContent(Encoding.UTF8.GetBytes(payload)));
        first.RequestUri = new Uri(route, UriKind.Relative);
        first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var created = await client.SendAsync(first, TestToken);
        using var second = Upload(key, filename, new ByteArrayContent([1]));
        second.RequestUri = first.RequestUri;
        using var conflict = await client.SendAsync(second, TestToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await factory.DisposeAsync();

        foreach (var secret in new[] { filename, key, credential, payload })
        {
            Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Entries, entry => entry.Properties.Any(property =>
                property.Value?.ToString()?.Contains(secret, StringComparison.Ordinal) == true));
        }

        Assert.DoesNotContain(logs.Entries, entry => entry.Properties.Any(property => property.Key == "QueryString"));
        foreach (var statusCode in new[] { 201, 409 })
        {
            Assert.Contains(logs.Entries, entry =>
                entry.Properties.Contains(new KeyValuePair<string, object?>("Method", "POST"))
                && entry.Properties.Contains(new KeyValuePair<string, object?>("StatusCode", statusCode))
                && entry.Properties.Any(property => property is { Key: "Duration", Value: double elapsed } && elapsed >= 0));
        }
    }

    [Fact]
    public async Task Unsafe_storage_fault_is_sanitized_and_correlated()
    {
        using var directory = new BronzeTestDirectory();
        var logs = new ErrorLogCapture();
        var requestTraceId = ActivityTraceId.CreateRandom();
        var observation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "FiscalDataPlatform.Bronze",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == requestTraceId)
                {
                    observation.TrySetResult(string.Join(",", activity.Tags));
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        await File.WriteAllTextAsync(directory.Root, "synthetic invalid storage root", TestToken);
        await using var factory = Host(directory.Root, logs: logs);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");
        const string filename = "private-synthetic.csv";
        const string payload = "private-synthetic-body";
        const string credential = "synthetic-client-credential";
        var key = Guid.NewGuid().ToString();
        using var upload = Upload(key, filename, new ByteArrayContent(Encoding.UTF8.GetBytes(payload)));
        upload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        upload.Headers.Add("traceparent", $"00-{requestTraceId}-{ActivitySpanId.CreateRandom()}-01");

        using var response = await client.SendAsync(upload, TestToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(TestToken);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("Internal Server Error", json.RootElement.GetProperty("title").GetString());
        var log = Assert.Single(logs.Entries);
        Assert.Equal("UnexpectedRequestFailure", log.EventId.Name);
        Assert.Equal(json.RootElement.GetProperty("traceId").GetString(), log.TraceId);
        Assert.Equal(requestTraceId.ToString(), log.TraceId);
        Assert.Null(log.Exception);
        var tags = await observation.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        Assert.Contains("error", tags);
        foreach (var secret in new[] { filename, payload, key, credential, directory.Root })
        {
            Assert.DoesNotContain(secret, body);
            Assert.DoesNotContain(secret, log.Message);
            Assert.DoesNotContain(secret, tags);
        }
    }

    private WebApplicationFactory<Program> Host(string root, string environment = "Development",
        IPAddress? peer = null, ErrorLogCapture? logs = null) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Bronze:RootPath", root);
            builder.UseSetting("Bronze:MaxUploadBytes", "1024");
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new PeerStartupFilter(peer ?? IPAddress.Loopback.MapToIPv6())));
            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    private static HttpRequestMessage Upload(string? key, string? name, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = content };
        content.Headers.ContentType = new MediaTypeHeaderValue(Binary);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (name is not null)
        {
            request.Headers.Add("X-Invoice-Filename", name);
        }

        return request;
    }

    private static async Task<HttpResponseMessage> SendUpload(HttpClient client, string key, string name, byte[] bytes)
    {
        using var request = Upload(key, name, new ByteArrayContent(bytes));
        return await client.SendAsync(request, TestToken);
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

    private sealed class WaitingStream : MemoryStream
    {
        public TaskCompletionSource<CancellationToken> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
