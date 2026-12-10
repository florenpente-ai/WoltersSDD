using System.Collections.Concurrent;
using System.Net;
using Azure.Core.Pipeline;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Infrastructure.Blob;
using Xunit;
using static FiscalDataPlatform.IntegrationTests.AzuritePipelineTests;

namespace FiscalDataPlatform.IntegrationTests;

[Collection("Azurite")]
public sealed class AzuritePublicationTests
{
    [AzuriteFact]
    public async Task Competing_partitioned_writes_have_disjoint_blocks_and_one_conditional_commit()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var firstGate = new CommitGate();
        using var secondGate = new CommitGate();
        using var leftHttp = new HttpClient(firstGate);
        using var rightHttp = new HttpClient(secondGate);
        var left = Ingestion(data, leftHttp);
        var right = Ingestion(data, rightHttp);
        var key = Guid.NewGuid();
        var id = IngestionId(key);
        var firstBytes = Payload(1);
        var secondBytes = Payload(2);
        var first = UploadToAsync(left, key, firstBytes, Token);
        var second = UploadToAsync(right, key, secondBytes, Token);
        try
        {
            await Task.WhenAll(firstGate.Reached, secondGate.Reached).WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.True(firstGate.Blocks.Count >= 2 && secondGate.Blocks.Count >= 2);
            Assert.Empty(firstGate.Blocks.Intersect(secondGate.Blocks));
            Assert.Null(await new BlobBronzeStore(data.Storage()).ReadMetadataAsync(id, Token));
            firstGate.Release();
            Assert.Equal(BronzeOutcome.Created, (await first).Outcome);
            secondGate.Release();
            Assert.Equal(BronzeOutcome.Conflict, (await second).Outcome);
            var stored = await data.Bronze.GetBlobClient($"{id}/content.bin").DownloadContentAsync(Token);
            Assert.Equal(firstBytes, stored.Value.Content.ToArray());
            Assert.Equal(Hash(firstBytes), (await right.ReadMetadataAsync(id, Token))?.Sha256);
        }
        finally
        {
            firstGate.Release();
            secondGate.Release();
            await Task.WhenAll(first, second);
        }
    }

    [AzuriteFact]
    public async Task Canceled_or_failed_commits_and_a_lost_acknowledgment_recover_through_another_process()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var root = new BronzeTestDirectory();
        await using var retryHost = await StartAsync(root.Root, data.ProcessSettings());
        using var retryClient = Client(retryHost);
        var bytes = Payload(3);

        foreach (var scenario in new[] { "cancel", "failure", "lost-response" })
        {
            using var gate = new CommitGate(afterCommit: scenario == "lost-response", reject: scenario == "failure");
            using var http = new HttpClient(gate);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var key = Guid.NewGuid();
            var id = IngestionId(key);
            var attempt = UploadToAsync(Ingestion(data, http), key, bytes, cancel.Token);
            try
            {
                await gate.Reached.WaitAsync(TimeSpan.FromSeconds(15), Token);
                using var observed = await retryClient.GetAsync($"{BronzeRoute}/{id}", Token);
                Assert.Equal(scenario == "lost-response" ? HttpStatusCode.OK : HttpStatusCode.NotFound, observed.StatusCode);
                if (scenario == "failure")
                {
                    gate.Release();
                    var error = await Assert.ThrowsAsync<Azure.RequestFailedException>(() => attempt);
                    Assert.Equal(409, error.Status);
                }
                else
                {
                    await cancel.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
                }

                using var retried = await UploadAsync(retryClient, key, "blocks.json", bytes);
                Assert.Equal(scenario == "lost-response" ? HttpStatusCode.OK : HttpStatusCode.Created, retried.StatusCode);
                Assert.Equal(bytes, await retryClient.GetByteArrayAsync($"{BronzeRoute}/{id}/content", Token));
            }
            finally
            {
                await cancel.CancelAsync();
                gate.Release();
            }
        }
    }

    [AzuriteFact]
    public async Task Bronze_limits_unicode_metadata_and_failed_local_staging_preserve_existing_contract()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var root = new BronzeTestDirectory();
        var settings = data.ProcessSettings();
        settings["Bronze__MaxUploadBytes"] = "16";
        await using var host = await StartAsync(root.Root, settings);
        using var client = Client(host);
        var key = Guid.NewGuid();
        var name = new string('é', 125) + ".json";
        using var uploaded = await UploadAsync(client, key, name, []);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var meta = System.Text.Json.JsonSerializer.Deserialize<BronzeMetadata>(
            await uploaded.Content.ReadAsStringAsync(Token), System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Equal(name, meta.OriginalFileName);
        Assert.Equal(Hash([]), meta.Sha256);
        Assert.Empty(await client.GetByteArrayAsync($"{BronzeRoute}/{meta.IngestionId}/content", Token));

        var limitKey = Guid.NewGuid();
        foreach (var chunked in new[] { false, true })
        {
            using var over = await UploadAsync(client, limitKey, "limit.json", new byte[17], chunked);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
        }

        var store = new BlobBronzeStore(data.Storage());
        string? stagedDirectory = null;
        await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(IngestionId(limitKey), async (stream, token) =>
        {
            stagedDirectory = Path.GetDirectoryName(Assert.IsType<FileStream>(stream).Name);
            await stream.WriteAsync(new byte[8], token);
            throw new IOException("Synthetic staging failure.");
        }, Token));
        Assert.NotNull(stagedDirectory);
        Assert.False(Directory.Exists(stagedDirectory));
        using var missing = await client.GetAsync($"{BronzeRoute}/{IngestionId(limitKey)}", Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var retried = await UploadAsync(client, limitKey, "limit.json", new byte[16], chunked: true);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);

        await data.Bronze.GetBlobClient($"{meta.IngestionId}/content.bin")
            .SetMetadataAsync(new Dictionary<string, string>(), cancellationToken: Token);
        foreach (var suffix in new[] { "", "/content" })
        {
            using var invalid = await client.GetAsync($"{BronzeRoute}/{meta.IngestionId}{suffix}", Token);
            Assert.Equal(HttpStatusCode.InternalServerError, invalid.StatusCode);
        }
    }

    private static byte[] Payload(byte value)
    {
        var bytes = new byte[5 * 1024 * 1024];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static BronzeIngestion Ingestion(AzuriteTestData data, HttpClient http) =>
        new(new BlobBronzeStore(data.Storage(AzuriteStorage.CreateClient(new HttpClientTransport(http)))),
            TimeProvider.System, 10 * 1024 * 1024);

    private static async Task<BronzeUpload> UploadToAsync(BronzeIngestion ingestion, Guid key, byte[] bytes, CancellationToken token)
    {
        await using var source = new MemoryStream(bytes, writable: false);
        return await ingestion.UploadAsync("blocks.json", key.ToString("D"), source, bytes.Length, token);
    }

    private sealed class CommitGate(bool afterCommit = false, bool reject = false) : DelegatingHandler(new SocketsHttpHandler
    {
        UseProxy = false,
        ActivityHeadersPropagator = null
    })
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ConcurrentBag<string> Blocks { get; } = [];
        internal Task Reached => _reached.Task;
        internal void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            if (request.Method == HttpMethod.Put && query.Contains("comp=blocklist", StringComparison.Ordinal))
            {
                Assert.Equal("*", Assert.Single(request.Headers.GetValues("If-None-Match")));
                Assert.True(request.Headers.Contains("x-ms-meta-bronze_entry_v1"));
                if (afterCommit)
                {
                    using var response = await base.SendAsync(request, cancellationToken);
                    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                    _reached.TrySetResult();
                    await _released.Task.WaitAsync(cancellationToken);
                    throw new HttpRequestException("Synthetic lost acknowledgment.");
                }

                _reached.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken);
                if (reject)
                {
                    var failure = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("<Error><Code>SyntheticWriteFailure</Code><Message>synthetic</Message></Error>",
                            System.Text.Encoding.UTF8, "application/xml")
                    };
                    failure.Headers.Add("x-ms-error-code", "SyntheticWriteFailure");
                    return failure;
                }
            }
            else if (request.Method == HttpMethod.Put && query.Contains("comp=block&", StringComparison.Ordinal))
            {
                Blocks.Add(Assert.Single(query.TrimStart('?').Split('&'), item => item.StartsWith("blockid=", StringComparison.Ordinal)));
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
