using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Pipeline;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Blob;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

[Collection("Azurite")]
public sealed class AzuritePipelineTests
{
    internal const string BronzeRoute = "/api/bronze/ingestions";
    internal const string GoldRoute = "/api/gold/snapshots/v1";
    internal static CancellationToken Token => TestContext.Current.CancellationToken;

    [AzuriteFact]
    public async Task Fixtures_keep_totals_provenance_and_integrity_across_providers_and_host_restarts()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var root = new BronzeTestDirectory();
        var files = new[] { "invoices.csv", "invoices.json", "malformed.json" };
        var payloads = new[]
        {
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "samples", "bronze", files[0]), Token),
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "samples", "bronze", files[1]), Token),
            "[{},"u8.ToArray()
        };
        var keys = files.Select(_ => Guid.NewGuid()).ToArray();
        var ids = keys.Select(IngestionId).ToArray();
        var bronzeLocalPath = Path.Combine(root.Root, "bronze");

        await using (var local = await StartAsync(root.Root))
        using (var client = Client(local))
        {
            using var seed = await UploadAsync(client, keys[0], files[0], payloads[0]);
            Assert.Equal(HttpStatusCode.Created, seed.StatusCode);
        }

        GoldSummary summary;
        var originalSilver = new byte[files.Length][];
        var originalBronzeETags = new Azure.ETag[files.Length];
        var reservedVersion = data.Silver.GetBlobClient($"{ids[1]}/v2.json");
        await using (var first = await StartAsync(root.Root, data.ProcessSettings()))
        using (var client = Client(first))
        {
            using var missing = await client.GetAsync($"{BronzeRoute}/{ids[0]}", Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            for (var i = 0; i < files.Length; i++)
            {
                using var upload = await UploadAsync(client, keys[i], files[i], payloads[i]);
                Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
                var metadata = Assert.IsType<BronzeMetadata>(await upload.Content.ReadFromJsonAsync<BronzeMetadata>(Token));
                Assert.Equal(ids[i], metadata.IngestionId);
                Assert.Equal(Hash(payloads[i]), metadata.Sha256);
                Assert.Equal(payloads[i], await client.GetByteArrayAsync($"{BronzeRoute}/{ids[i]}/content", Token));
                originalBronzeETags[i] = (await data.Bronze.GetBlobClient($"{ids[i]}/content.bin").GetPropertiesAsync(cancellationToken: Token)).Value.ETag;
                await ProcessSilverAsync(client, ids[i], i == 2 ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created);
                var silver = await client.GetFromJsonAsync<SilverResult>(SilverRoute(ids[i]), Token);
                Assert.Equal(i == 2 ? null : new SilverCounts(5, 2, 1, 2), silver!.Counts);
                originalSilver[i] = await BytesAsync(data.Silver.GetBlobClient($"{ids[i]}/v1.json"));
            }

            await reservedVersion.UploadAsync(BinaryData.FromString("unused"), cancellationToken: Token);
            using var generated = await GenerateAsync(client, ids);
            Assert.Equal(HttpStatusCode.Created, generated.StatusCode);
            summary = Assert.IsType<GoldSummary>(await generated.Content.ReadFromJsonAsync<GoldSummary>(Token));
            Assert.Equal($"{GoldRoute}/{summary.SnapshotId}", generated.Headers.Location?.OriginalString);
        }

        if (Environment.GetEnvironmentVariable("FISCAL_TEST_AZURITE_RECREATE") == "1")
        {
            await data.RecreateComposeServiceAsync(Token);
        }

        await using var restarted = await StartAsync(root.Root, data.ProcessSettings());
        using var next = Client(restarted);
        using var bronzeReplay = await UploadAsync(next, keys[0], files[0], payloads[0]);
        Assert.Equal(HttpStatusCode.OK, bronzeReplay.StatusCode);
        await ProcessSilverAsync(next, ids[0], HttpStatusCode.OK);
        await ProcessSilverAsync(next, ids[2], HttpStatusCode.UnprocessableEntity);
        using var replay = await GenerateAsync(next, ids.Reverse().ToArray());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(summary, await replay.Content.ReadFromJsonAsync<GoldSummary>(Token));
        var location = replay.Headers.Location!.OriginalString;
        var totals = await next.GetFromJsonAsync<JsonElement>(location + "/aggregates", Token);
        var eur = Assert.Single(totals.GetProperty("totalsByCurrency").EnumerateArray());
        Assert.Equal("EUR", eur.GetProperty("currency").GetString());
        Assert.Equal(2, eur.GetProperty("invoiceCount").GetInt32());
        Assert.Equal("150.00", eur.GetProperty("netAmount").GetString());
        Assert.Equal("31.50", eur.GetProperty("vatAmount").GetString());
        Assert.Equal("181.50", eur.GetProperty("grossAmount").GetString());
        var quality = (await next.GetFromJsonAsync<JsonElement>(location + "/quality", Token)).GetProperty("quality")
            .Deserialize<GoldQuality>(JsonSerializerOptions.Web)!;
        Assert.Equal(new GoldDecisionCounts(2, 2, 0, 0), quality.GoldDecisions);
        Assert.Equal(new GoldReasonCount("invalid_json_syntax", 1), Assert.Single(quality.DocumentRejectionReasons));

        var goldBlob = data.Gold.GetBlobClient($"v1/{summary.SnapshotId}.json");
        var originalGold = await BytesAsync(goldBlob);
        using var persisted = JsonDocument.Parse(originalGold);
        Assert.Equal(4, persisted.RootElement.GetProperty("lineage").GetArrayLength());
        for (var i = 0; i < ids.Length; i++)
        {
            var reference = Assert.Single(persisted.RootElement.GetProperty("sources").EnumerateArray(),
                source => source.GetProperty("ingestionId").GetString() == ids[i]);
            Assert.Equal(Hash(originalSilver[i]), reference.GetProperty("resultSha256").GetString());
            Assert.Equal(Hash(payloads[i]), reference.GetProperty("sourceSha256").GetString());
            Assert.Equal(originalSilver[i], await BytesAsync(data.Silver.GetBlobClient($"{ids[i]}/v1.json")));
            Assert.Equal(originalBronzeETags[i], (await data.Bronze.GetBlobClient($"{ids[i]}/content.bin")
                .GetPropertiesAsync(cancellationToken: Token)).Value.ETag);
        }

        Assert.Equal("unused", Encoding.UTF8.GetString(await BytesAsync(reservedVersion)));
        var changedSilver = data.Silver.GetBlobClient($"{ids[0]}/v1.json");
        await changedSilver.UploadAsync(BinaryData.FromBytes([.. originalSilver[0], (byte)' ']), overwrite: true, cancellationToken: Token);
        using var incompatible = await GenerateAsync(next, ids);
        Assert.Equal(HttpStatusCode.InternalServerError, incompatible.StatusCode);
        Assert.Equal(originalGold, await BytesAsync(goldBlob));
        Assert.Equal(summary, await next.GetFromJsonAsync<GoldSummary>(location, Token));
        await changedSilver.DeleteAsync(cancellationToken: Token);
        await changedSilver.UploadAsync(BinaryData.FromString("{}"), cancellationToken: Token);
        using var inconsistent = await GenerateAsync(next, [ids[0]]);
        Assert.Equal(HttpStatusCode.InternalServerError, inconsistent.StatusCode);
        await changedSilver.DeleteAsync(cancellationToken: Token);
        using var absent = await GenerateAsync(next, [ids[0]]);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);

        var bronze = data.Bronze.GetBlobClient($"{ids[1]}/content.bin");
        var properties = (await bronze.GetPropertiesAsync(cancellationToken: Token)).Value;
        var corrupted = payloads[1].ToArray();
        corrupted[0] ^= 1;
        await bronze.UploadAsync(BinaryData.FromBytes(corrupted), new Azure.Storage.Blobs.Models.BlobUploadOptions
        {
            Metadata = properties.Metadata
        }, Token);
        var integrity = await ProcessSilverAsync(next, ids[1], HttpStatusCode.UnprocessableEntity);
        Assert.Contains("bronze_integrity_mismatch", integrity);
        Assert.Equal(originalSilver[1], await BytesAsync(data.Silver.GetBlobClient($"{ids[1]}/v1.json")));

        await using var returnedLocal = await StartAsync(root.Root);
        using var localClient = Client(returnedLocal);
        Assert.Equal(payloads[0], await localClient.GetByteArrayAsync($"{BronzeRoute}/{ids[0]}/content", Token));
        using var noLocalBlob = await localClient.GetAsync($"{BronzeRoute}/{ids[1]}", Token);
        Assert.Equal(HttpStatusCode.NotFound, noLocalBlob.StatusCode);
        Assert.Equal(payloads[0], await File.ReadAllBytesAsync(Path.Combine(bronzeLocalPath, "committed", ids[0], "content.bin"), Token));
    }

    [AzuriteFact]
    public async Task Oversized_committed_Silver_is_rejected_before_Gold_publication()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var root = new BronzeTestDirectory();
        await using var host = await StartAsync(root.Root, data.ProcessSettings());
        using var client = Client(host);
        var id = IngestionId(Guid.NewGuid());
        await data.Silver.CreateAsync(cancellationToken: Token);
        await using (var oversized = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite,
            FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
        {
            oversized.SetLength(GoldManifest.MaxSilverResultBytes + 1L);
            await data.Silver.GetBlobClient($"{id}/v1.json").UploadAsync(oversized, cancellationToken: Token);
        }

        using var rejected = await GenerateAsync(client, [id]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        var snapshot = GoldManifest.Create("v1", "v1", [id]).SnapshotId;
        using var missing = await client.GetAsync($"{GoldRoute}/{snapshot}", Token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [AzuriteFact]
    public async Task Orchestrator_reuses_committed_Silver_and_publishes_Gold_once_after_failure_before_publication()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        var storage = data.Storage();
        var silverStore = new BlobSilverStore(storage);
        var backingGoldStore = new BlobGoldStore(storage);
        var goldStore = new FaultOnFirstGoldPublication(backingGoldStore, commitBeforeFailure: false);
        var bronze = new BronzeIngestion(new BlobBronzeStore(storage), TimeProvider.System, 1024 * 1024);
        using var silver = new SilverProcessor(bronze, silverStore);
        using var gold = new GoldProcessor(silverStore, goldStore);
        var pipeline = new PipelineOrchestrator(silver, gold);
        var firstId = await UploadBronze(bronze, Guid.NewGuid(), "[]");
        var rejectedId = await UploadBronze(bronze, Guid.NewGuid(), "[");
        var selection = new[] { firstId, rejectedId };
        var request = PipelineRequest.Create(selection);
        var snapshotId = GoldManifest.Create("v1", "v1", selection).SnapshotId;
        var snapshotBlob = data.Gold.GetBlobClient($"v1/{snapshotId}.json");

        var failure = await Assert.ThrowsAsync<PipelineActivityException>(() =>
            pipeline.ExecuteAsync(request, "azurite-gold-failure", Token));

        Assert.Equal(PipelineActivityTypes.Gold, failure.ActivityType);
        Assert.Null(await backingGoldStore.ReadAsync(snapshotId, Token));
        Assert.Empty(await data.Gold.GetBlobsAsync(cancellationToken: Token).ToArrayAsync(Token));
        var committedSilver = (await data.Silver.GetBlobsAsync(cancellationToken: Token).ToArrayAsync(Token))
            .ToDictionary(item => item.Name, item => item.Properties.ETag);
        Assert.Equal(selection.Select(id => $"{id}/v1.json").Order(StringComparer.Ordinal),
            committedSilver.Keys.Order(StringComparer.Ordinal));

        var retry = await pipeline.ExecuteAsync(request, "azurite-gold-retry", Token);

        Assert.Equal("completed", retry.Status);
        Assert.Equal(["replayed", "replayed", "published"], retry.Activities.Select(item => item.PublicationDisposition));
        Assert.Equal(snapshotId, retry.GoldReference!.SnapshotId);
        var snapshot = await backingGoldStore.ReadAsync(snapshotId, Token);
        Assert.NotNull(snapshot);
        Assert.Equal(retry.GoldReference, snapshot.Summary);
        Assert.Equal(selection.Order(StringComparer.Ordinal), snapshot.Sources.Select(source => source.IngestionId));
        Assert.Equal(new GoldSourceCounts(2, 1, 1), snapshot.Quality.Sources);
        var goldETag = (await snapshotBlob.GetPropertiesAsync(cancellationToken: Token)).Value.ETag;

        var replay = await pipeline.ExecuteAsync(request, "azurite-gold-replay", Token);

        Assert.All(replay.Activities, item => Assert.Equal("replayed", item.PublicationDisposition));
        Assert.Equal(retry.GoldReference, replay.GoldReference);
        Assert.Equal(2, goldStore.PublishCalls);
        var goldBlob = Assert.Single(await data.Gold.GetBlobsAsync(cancellationToken: Token).ToArrayAsync(Token));
        Assert.Equal(snapshotBlob.Name, goldBlob.Name);
        Assert.Equal(goldETag, (await snapshotBlob.GetPropertiesAsync(cancellationToken: Token)).Value.ETag);
        var replayedSilver = await data.Silver.GetBlobsAsync(cancellationToken: Token).ToArrayAsync(Token);
        Assert.Equal(committedSilver.Count, replayedSilver.Length);
        Assert.All(replayedSilver, item => Assert.Equal(committedSilver[item.Name], item.Properties.ETag));
    }

    [AzuriteFact]
    public async Task Orchestrator_replays_partial_Silver_progress_and_resolves_committed_Gold_after_lost_response()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        var storage = data.Storage();
        var bronzeStore = new BlobBronzeStore(storage);
        var silverStore = new BlobSilverStore(storage);
        var goldStore = new FaultOnFirstGoldPublication(new BlobGoldStore(storage), commitBeforeFailure: true);
        var bronze = new BronzeIngestion(bronzeStore, TimeProvider.System, 1024 * 1024);
        using var silver = new SilverProcessor(bronze, silverStore);
        using var gold = new GoldProcessor(silverStore, goldStore);
        var pipeline = new PipelineOrchestrator(silver, gold);

        var firstKey = Guid.NewGuid();
        var missingKey = Guid.NewGuid();
        var rejectedKey = Guid.NewGuid();
        var firstId = await UploadBronze(bronze, firstKey, "[]");
        var missingId = AzuritePipelineTests.IngestionId(missingKey);
        var rejectedId = await UploadBronze(bronze, rejectedKey, "[");
        var selection = new[] { firstId, missingId, rejectedId };

        var partial = await pipeline.ExecuteAsync(PipelineRequest.Create(selection), "azurite-partial", Token);

        Assert.Equal("failed", partial.Status);
        Assert.Equal(PipelineFailureCodes.BronzeIngestionNotFound, partial.Activities[1].FailureCode);
        Assert.Equal(PipelineActivityStatuses.Completed, partial.Activities[2].Status);
        Assert.Equal(PipelineActivityStatuses.Blocked, partial.Activities[3].Status);
        var firstSilver = await BytesAsync(data.Silver.GetBlobClient($"{firstId}/v1.json"));
        var rejectedSilver = await BytesAsync(data.Silver.GetBlobClient($"{rejectedId}/v1.json"));
        Assert.Equal(2, await data.Silver.GetBlobsAsync(cancellationToken: Token).CountAsync(Token));

        var restoredId = await UploadBronze(bronze, missingKey, "[]");
        Assert.Equal(missingId, restoredId);
        await Assert.ThrowsAsync<PipelineActivityException>(() =>
            pipeline.ExecuteAsync(PipelineRequest.Create(selection), "azurite-gold-commit", Token));
        Assert.Equal(firstSilver, await BytesAsync(data.Silver.GetBlobClient($"{firstId}/v1.json")));
        Assert.Equal(rejectedSilver, await BytesAsync(data.Silver.GetBlobClient($"{rejectedId}/v1.json")));

        var replay = await pipeline.ExecuteAsync(PipelineRequest.Create(selection), "azurite-replay", Token);

        Assert.Equal("completed", replay.Status);
        Assert.Equal(PipelineActivityStatuses.Completed, replay.Activities[2].Status);
        Assert.Equal(SilverResult.DocumentRejected, replay.Activities[2].SilverBusinessStatus);
        Assert.All(replay.Activities, item => Assert.Equal("replayed", item.PublicationDisposition));
        Assert.Equal(goldStore.CommittedSnapshotId, replay.GoldReference!.SnapshotId);
        Assert.Equal(1, goldStore.PublishCalls);
        Assert.Equal(3, await data.Silver.GetBlobsAsync(cancellationToken: Token).CountAsync(Token));
        Assert.Single(await data.Gold.GetBlobsAsync(cancellationToken: Token).ToArrayAsync(Token));
    }

    [AzuriteFact]
    public async Task Independent_processes_publish_once_for_each_layer_and_read_complete_records()
    {
        await using var data = new AzuriteTestData();
        await data.CheckAsync(Token);
        using var root = new BronzeTestDirectory();
        var settings = data.ProcessSettings();
        await using var first = await StartAsync(root.Root, settings);
        await using var second = await StartAsync(root.Root, settings);
        using var left = Client(first);
        using var right = Client(second);
        var clients = new[] { left, right };

        var matchedKey = Guid.NewGuid();
        var matchedId = IngestionId(matchedKey);
        var bronzeRace = Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var response = await UploadAsync(clients[i % 2], matchedKey, "same.json", "[]"u8.ToArray());
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
        }));
        await ObserveAsync(clients, $"{BronzeRoute}/{matchedId}", body => Assert.Equal(matchedId, body.GetProperty("ingestionId").GetString()));
        AssertOneWinner(await bronzeRace);

        var conflictKey = Guid.NewGuid();
        var conflicting = new[] { "[ ]"u8.ToArray(), "[  ]"u8.ToArray() };
        var conflictRace = await Task.WhenAll(clients.Select(async (client, i) =>
        {
            using var response = await UploadAsync(client, conflictKey, "conflict.json", conflicting[i]);
            return (response.StatusCode, Body: conflicting[i]);
        }));
        var winner = Assert.Single(conflictRace, result => result.StatusCode == HttpStatusCode.Created);
        Assert.Single(conflictRace, result => result.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(winner.Body, await right.GetByteArrayAsync($"{BronzeRoute}/{IngestionId(conflictKey)}/content", Token));
        using var another = await UploadAsync(right, Guid.NewGuid(), "same.json", "[]"u8.ToArray());
        Assert.Equal(HttpStatusCode.Created, another.StatusCode);

        var silverRoute = SilverRoute(matchedId);
        var silverRace = Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var response = await clients[i % 2].PostAsync(silverRoute, null, Token);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
        }));
        await ObserveAsync(clients, silverRoute, body => Assert.Equal(0, body.GetProperty("counts").GetProperty("total").GetInt32()));
        AssertOneWinner(await silverRace);

        var snapshot = GoldManifest.Create("v1", "v1", [matchedId]).SnapshotId;
        var goldRace = Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var response = await GenerateAsync(clients[i % 2], [matchedId]);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Token));
        }));
        await ObserveAsync(clients, $"{GoldRoute}/{snapshot}/quality",
            body => Assert.Equal(1, body.GetProperty("quality").GetProperty("sources").GetProperty("completed").GetInt32()));
        AssertOneWinner(await goldRace);
        Assert.Single(await data.Gold.GetBlobsAsync(cancellationToken: Token).ToArrayAsync());
    }

    internal static Task<PublicationProcessTests.ReviewHost> StartAsync(string root, IReadOnlyDictionary<string, string>? settings = null)
    {
        Directory.CreateDirectory(root);
        return PublicationProcessTests.StartHostAsync(Path.Combine(root, "bronze"), Path.Combine(root, "silver"), Token,
            Path.Combine(root, "gold"), settings);
    }

    internal static HttpClient Client(PublicationProcessTests.ReviewHost host) =>
        new() { BaseAddress = new Uri(host.Address), Timeout = TimeSpan.FromSeconds(20) };

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string IngestionId(Guid key) => Hash(Encoding.ASCII.GetBytes($"fiscal-bronze-v1:{key:D}"));
    internal static string SilverRoute(string id) => $"/api/silver/ingestions/{id}/processing/v1";

    internal static Task<HttpResponseMessage> GenerateAsync(HttpClient client, string[] ids) =>
        client.PostAsJsonAsync(GoldRoute, new { silverRulesVersion = "v1", ingestionIds = ids }, Token);

    private static async Task<string> UploadBronze(BronzeIngestion bronze, Guid key, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await using var content = new MemoryStream(bytes, writable: false);
        var result = await bronze.UploadAsync("pipeline.json", key.ToString("D"), content, bytes.Length, Token);
        Assert.NotNull(result.Metadata);
        return result.Metadata.IngestionId;
    }

    internal static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid key, string name, byte[] bytes,
        bool chunked = false, CancellationToken? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BronzeRoute) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("Idempotency-Key", key.ToString("D"));
        request.Headers.Add("X-Invoice-Filename", Uri.EscapeDataString(name));
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
        }

        return await client.SendAsync(request, token ?? Token);
    }

    private static async Task<string> ProcessSilverAsync(HttpClient client, string id, HttpStatusCode status)
    {
        using var response = await client.PostAsync(SilverRoute(id), null, Token);
        Assert.Equal(status, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Token);
    }

    private static async Task<byte[]> BytesAsync(Azure.Storage.Blobs.BlobClient blob) =>
        (await blob.DownloadContentAsync(Token)).Value.Content.ToArray();

    private static async Task ObserveAsync(HttpClient[] hosts, string route, Action<JsonElement> check)
    {
        for (var i = 0; i < 8; i++)
        {
            using var read = await hosts[i % hosts.Length].GetAsync(route, Token);
            if (read.StatusCode != HttpStatusCode.NotFound)
            {
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
                check(await read.Content.ReadFromJsonAsync<JsonElement>(Token));
            }
        }
    }

    private static void AssertOneWinner((HttpStatusCode StatusCode, string Body)[] results)
    {
        var winner = Assert.Single(results, item => item.StatusCode == HttpStatusCode.Created);
        Assert.Equal(results.Length - 1, results.Count(item => item.StatusCode == HttpStatusCode.OK));
        Assert.All(results, item => Assert.Equal(winner.Body, item.Body));
    }

    private sealed class FaultOnFirstGoldPublication(IGoldSnapshotStore inner, bool commitBeforeFailure) : IGoldSnapshotStore
    {
        public int PublishCalls { get; private set; }
        public string? CommittedSnapshotId { get; private set; }

        public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken) =>
            inner.ReadAsync(snapshotId, cancellationToken);

        public async Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken)
        {
            PublishCalls++;
            if (PublishCalls == 1 && !commitBeforeFailure)
            {
                throw new IOException("synthetic failure before commit");
            }

            var result = await inner.PublishAsync(snapshot, cancellationToken);
            CommittedSnapshotId = result.Snapshot.Summary.SnapshotId;
            if (PublishCalls == 1)
            {
                throw new IOException("synthetic response loss after commit");
            }

            return result;
        }
    }
}
