using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Silver;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class PublicationProcessTests
{
    [Fact]
    public async Task Independent_processes_publish_once_for_Bronze_and_Silver()
    {
        var token = TestContext.Current.CancellationToken;
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        await using var first = await StartHostAsync(bronze.Root, silver.Root, token);
        await using var second = await StartHostAsync(bronze.Root, silver.Root, token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var hosts = new[] { first.Address, second.Address };

        for (var round = 0; round < 3; round++)
        {
            var key = Guid.NewGuid().ToString();
            var uploads = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{hosts[index % 2]}/api/bronze/ingestions")
                {
                    Content = new ByteArrayContent("[]"u8.ToArray())
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Headers.Add("X-Invoice-Filename", "synthetic-race.json");
                request.Headers.Add("Idempotency-Key", key);
                using var response = await client.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                return (response.StatusCode, Metadata: await response.Content.ReadFromJsonAsync<BronzeMetadata>(token));
            }));

            var uploaded = Assert.Single(uploads, result => result.StatusCode == HttpStatusCode.Created);
            Assert.Equal(11, uploads.Count(result => result.StatusCode == HttpStatusCode.OK));
            Assert.All(uploads, result => Assert.Equal(uploaded.Metadata, result.Metadata));
            var id = uploaded.Metadata!.IngestionId;
            var route = $"/api/silver/ingestions/{id}/processing/v1";
            var runs = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
            {
                using var response = await client.PostAsync($"{hosts[index % 2]}{route}", null, token);
                response.EnsureSuccessStatusCode();
                return (response.StatusCode, Body: await response.Content.ReadAsStringAsync(token));
            }));

            var published = Assert.Single(runs, result => result.StatusCode == HttpStatusCode.Created);
            Assert.Equal(11, runs.Count(result => result.StatusCode == HttpStatusCode.OK));
            Assert.All(runs, result => Assert.Equal(published.Body, result.Body));
            var committed = Assert.IsType<SilverResult>(
                await client.GetFromJsonAsync<SilverResult>($"{second.Address}{route}", token));
            Assert.Equal(uploaded.Metadata.Sha256, committed.SourceSha256);
            Assert.Equal(new SilverCounts(0, 0, 0, 0), committed.Counts);
            Assert.Single(Directory.GetFiles(Path.Combine(silver.Root, id)));
        }

        Assert.Equal(3, Directory.GetDirectories(Path.Combine(bronze.Root, "committed")).Length);
    }

    [Fact]
    public async Task Independent_processes_publish_Gold_once_and_read_only_complete_snapshots()
    {
        var token = TestContext.Current.CancellationToken;
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        using var gold = new BronzeTestDirectory();
        var id = new string('a', 64);
        var hash = new string('b', 64);
        var source = new LocalSilverStore(silver.Root, bronze.Root);
        await source.PublishAsync(new(id, "v1", hash, "json", SilverResult.Completed, new(0, 0, 0, 0), [], [], []), token);
        await using var first = await StartHostAsync(bronze.Root, silver.Root, token, gold.Root);
        await using var second = await StartHostAsync(bronze.Root, silver.Root, token, gold.Root);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var hosts = new[] { first.Address, second.Address };
        const string route = "/api/gold/snapshots/v1";
        var manifest = GoldManifest.Create("v1", "v1", [id]);
        var resource = $"{route}/{manifest.SnapshotId}";
        using var before = await client.GetAsync($"{first.Address}{resource}", token);
        Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);

        var runs = Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            using var response = await client.PostAsJsonAsync($"{hosts[index % 2]}{route}",
                new { silverRulesVersion = "v1", ingestionIds = new[] { id } }, token);
            response.EnsureSuccessStatusCode();
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<GoldSummary>(token));
        }));
        for (var index = 0; index < 12; index++)
        {
            using var response = await client.GetAsync($"{hosts[index % 2]}{resource}/quality", token);
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal(manifest.SnapshotId, body.GetProperty("snapshotId").GetString());
                Assert.Equal(1, body.GetProperty("quality").GetProperty("sources").GetProperty("completed").GetInt32());
            }
        }

        var replies = await runs;
        var created = Assert.Single(replies, reply => reply.StatusCode == HttpStatusCode.Created);
        Assert.Equal(11, replies.Count(reply => reply.StatusCode == HttpStatusCode.OK));
        Assert.All(replies, reply => Assert.Equal(created.Item2, reply.Item2));
        Assert.Equal(created.Item2, await client.GetFromJsonAsync<GoldSummary>($"{second.Address}{resource}", token));
        Assert.Single(Directory.GetFiles(Path.Combine(gold.Root, "v1")));
    }

    internal static async Task<ReviewHost> StartHostAsync(string bronze, string silver, CancellationToken token,
        string? gold = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = Path.GetDirectoryName(silver)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            ArgumentList =
            {
                typeof(Program).Assembly.Location, "--environment", "Development", "--urls", "http://127.0.0.1:0"
            }
        };
        startInfo.Environment["Bronze__RootPath"] = bronze;
        startInfo.Environment["Silver__RootPath"] = silver;
        if (gold is not null)
        {
            startInfo.Environment["Gold__RootPath"] = gold;
        }
        startInfo.Environment["Storage__Provider"] = "FileSystem";
        if (settings is not null)
        {
            foreach (var (key, value) in settings)
            {
                startInfo.Environment[key] = value;
            }
        }

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the test host.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                using var entry = JsonDocument.Parse(line);
                if (entry.RootElement.GetProperty("Message").GetString() is { } message
                    && message.StartsWith("Now listening on: http://127.0.0.1:", StringComparison.Ordinal))
                {
                    return new ReviewHost(process, message["Now listening on: ".Length..], process.StandardOutput.ReadToEndAsync());
                }
            }

            throw new InvalidOperationException("The test host exited before opening its loopback listener.");
        }
        catch
        {
            using (process)
            {
                await StopAsync(process);
            }

            throw;
        }
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    internal sealed class ReviewHost(Process process, string address, Task<string> output) : IAsyncDisposable
    {
        internal string Address { get; } = address;

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                await StopAsync(process);
                await output;
            }
        }
    }
}
