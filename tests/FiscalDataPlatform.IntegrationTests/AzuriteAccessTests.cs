using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core.Diagnostics;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs.Models;
using FiscalDataPlatform.Infrastructure.Blob;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;
using static FiscalDataPlatform.IntegrationTests.AzuritePipelineTests;

namespace FiscalDataPlatform.IntegrationTests;

[Collection("Azurite")]
public sealed class AzuriteAccessTests(WebApplicationFactory<Program> application) : IClassFixture<WebApplicationFactory<Program>>
{
    [Theory]
    [InlineData("Storage:Provider", "synthetic-unknown-provider")]
    [InlineData("Storage:AzureBlob:BronzeContainer", "INVALID-synthetic")]
    [InlineData("Storage:AzureBlob:GoldContainer", "silver")]
    [InlineData("Storage:AzureBlob:ConnectionString", "synthetic-remote-connection")]
    public async Task Invalid_settings_fail_startup_without_echoing_values(string key, string value)
    {
        await using var host = application.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Storage:Provider", "AzureBlob");
            builder.UseSetting(key, value);
        });
        var exception = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("Storage:", exception.Message);
        Assert.DoesNotContain(value, exception.Message);
    }

    [AzuriteFact]
    public async Task Denied_requests_do_not_provision_containers_and_public_containers_are_refused()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        foreach (var (environment, peer, expected) in new[]
        {
            ("Production", IPAddress.Loopback, HttpStatusCode.NotFound),
            ("Development", IPAddress.Parse("192.0.2.1"), HttpStatusCode.NotFound),
            ("Development", IPAddress.Loopback, HttpStatusCode.BadRequest)
        })
        {
            await using var host = Host(data, environment, peer);
            using var client = host.CreateClient();
            using var bronze = await client.GetAsync($"{BronzeRoute}/malformed", Token);
            using var silver = await client.PostAsync(SilverRoute("malformed"), null, Token);
            using var gold = await GenerateAsync(client, ["malformed"]);
            Assert.All(new[] { bronze, silver, gold }, response => Assert.Equal(expected, response.StatusCode));
        }

        Assert.False((await data.Bronze.ExistsAsync(Token)).Value);
        Assert.False((await data.Silver.ExistsAsync(Token)).Value);
        Assert.False((await data.Gold.ExistsAsync(Token)).Value);
        await data.Bronze.CreateAsync(PublicAccessType.Blob, cancellationToken: Token);
        await using var allowed = Host(data, "Development", IPAddress.Loopback);
        using var permitted = allowed.CreateClient();
        using var refused = await UploadAsync(permitted, Guid.NewGuid(), "no-public.json", "[]"u8.ToArray());
        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        Assert.Empty(await data.Bronze.GetBlobsAsync(cancellationToken: Token).ToArrayAsync());
        await data.Bronze.SetAccessPolicyAsync(PublicAccessType.None, cancellationToken: Token);
        var key = Guid.NewGuid();
        using var created = await UploadAsync(permitted, key, "private.json", "[]"u8.ToArray());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var anonymous = new HttpClient();
        using var denied = await anonymous.GetAsync(data.Bronze.GetBlobClient($"{IngestionId(key)}/content.bin").Uri, Token);
        Assert.False(denied.IsSuccessStatusCode);
    }

    [AzuriteFact]
    public async Task Storage_errors_are_correlated_and_logs_traces_and_metrics_omit_private_values()
    {
        var seen = new ConcurrentQueue<string>();
        var logs = new ErrorLogCapture(LogLevel.Information);
        using var sdkLogs = new AzureEventSourceListener((_, message) => seen.Enqueue(message), System.Diagnostics.Tracing.EventLevel.Verbose);
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("FiscalDataPlatform", StringComparison.Ordinal)
                || source.Name.StartsWith("Azure", StringComparison.Ordinal) || source.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (var tag in activity.TagObjects)
                {
                    seen.Enqueue(tag.ToString());
                }
            }
        };
        ActivitySource.AddActivityListener(activities);
        using var meters = new MeterListener { InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("FiscalDataPlatform", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        }};
        meters.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                seen.Enqueue(tag.ToString());
            }
        });
        meters.Start();

        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        await using var host = Host(data, "Development", IPAddress.Loopback, logs);
        using var client = host.CreateClient();
        var key = Guid.NewGuid();
        var id = IngestionId(key);
        const string filename = "synthetic-private-diagnostics.json";
        const string payload = "synthetic-private-payload";
        using var uploaded = await UploadAsync(client, key, filename, Encoding.UTF8.GetBytes(payload));
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var blob = data.Bronze.GetBlobClient($"{id}/content.bin");
        await blob.SetMetadataAsync(new Dictionary<string, string> { ["bronze_entry_v1"] = "not-valid-base64" }, cancellationToken: Token);
        using var response = await client.GetAsync($"{BronzeRoute}/{id}?private=synthetic-query", Token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Token);
        using var problem = JsonDocument.Parse(body);
        var error = Assert.Single(logs.Entries, entry => entry.EventId.Name == "UnexpectedRequestFailure");
        Assert.Equal(error.TraceId, problem.RootElement.GetProperty("traceId").GetString());
        Assert.Null(error.Exception);
        Assert.NotEmpty(seen);
        foreach (var secret in new[] { data.Bronze.Name, filename, id, key.ToString(), payload, "synthetic-query",
            "not-valid-base64", "devstoreaccount1", "127.0.0.1:10000" })
        {
            Assert.DoesNotContain(secret, body);
            Assert.DoesNotContain(seen, value => value.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(logs.Entries, entry => entry.Message.Contains(secret, StringComparison.OrdinalIgnoreCase)
                || entry.Properties.Any(item => item.Value?.ToString()?.Contains(secret, StringComparison.OrdinalIgnoreCase) == true));
        }
    }

    [AzuriteFact]
    public async Task Aborted_API_request_cancels_the_SDK_before_publication_without_an_error_event()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        var logs = new ErrorLogCapture();
        using var pause = new PauseBlobWrite();
        using var sdkHttp = new HttpClient(pause);
        var storage = data.Storage(AzuriteStorage.CreateClient(new HttpClientTransport(sdkHttp)));
        await using var host = Host(data, "Development", IPAddress.Loopback, logs, storage);
        using var client = host.CreateClient();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var key = Guid.NewGuid();
        var id = IngestionId(key);
        var uploading = UploadAsync(client, key, "synthetic-abort.json", "[]"u8.ToArray(), token: cancel.Token);

        await pause.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uploading);
        await pause.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False((await data.Bronze.GetBlobClient($"{id}/content.bin").ExistsAsync(Token)).Value);
        Assert.DoesNotContain(logs.Entries, error => error.EventId.Name == "UnexpectedRequestFailure");
    }

    private WebApplicationFactory<Program> Host(AzuriteTestData data, string environment, IPAddress peer,
        ErrorLogCapture? logs = null, AzuriteStorage? storage = null) =>
        application.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            foreach (var (key, value) in data.ProcessSettings())
            {
                builder.UseSetting(key.Replace("__", ":", StringComparison.Ordinal), value);
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new PeerStartupFilter(peer));
                if (storage is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(storage));
                }
            });
            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    private sealed class PeerStartupFilter(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, Func<Task> following) =>
            {
                context.Connection.RemoteIpAddress = peer;
                return following();
            });
            next(app);
        };
    }

    private sealed class PauseBlobWrite() : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/content.bin", StringComparison.Ordinal))
            {
                Assert.Equal("*", Assert.Single(request.Headers.GetValues("If-None-Match")));
                Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Canceled.TrySetResult();
                    throw;
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
