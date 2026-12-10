using System.Text.Json;
using System.Text.Json.Nodes;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Infrastructure.Bronze;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class LocalBronzeStoreTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reopening_store_preserves_the_pair_and_ignores_staging()
    {
        using var directory = new BronzeTestDirectory();
        var first = Application(directory);
        var key = Guid.NewGuid().ToString();
        var created = await Upload(first, key, [1, 2, 3]);
        var id = created.Metadata!.IngestionId;
        var abandoned = new string('a', 64);
        Directory.CreateDirectory(Path.Combine(directory.Root, "staging", abandoned));

        var reopened = Application(directory);
        Assert.Null(await reopened.OpenContentAsync(abandoned, TestToken));
        Assert.Null(await reopened.ReadMetadataAsync(abandoned, TestToken));
        Assert.Equal(created.Metadata, await reopened.ReadMetadataAsync(id, TestToken));
        var replay = await Upload(reopened, key, [1, 2, 3]);
        Assert.Equal(BronzeOutcome.Replayed, replay.Outcome);
        Assert.Equal(created.Metadata, replay.Metadata);
        Assert.Equal(new byte[] { 1, 2, 3 }, await ReadBytes(reopened, id));

        File.Delete(Path.Combine(directory.Root, "committed", id, "content.bin"));
        await Assert.ThrowsAsync<IOException>(() => reopened.OpenContentAsync(id, TestToken));
        await Assert.ThrowsAsync<IOException>(() => reopened.ReadMetadataAsync(id, TestToken));
    }

    [Fact]
    public async Task An_empty_payload_still_requires_explicit_size_metadata()
    {
        using var directory = new BronzeTestDirectory();
        var application = Application(directory);
        var metadata = (await Upload(application, Guid.NewGuid().ToString(), [])).Metadata!;
        var sidecar = Path.Combine(directory.Root, "committed", metadata.IngestionId, "metadata.json");
        var entry = JsonNode.Parse(await File.ReadAllTextAsync(sidecar, TestToken))!;
        Assert.True(entry["Metadata"]!.AsObject().Remove("SizeBytes"));
        await File.WriteAllTextAsync(sidecar, entry.ToJsonString(), TestToken);

        await Assert.ThrowsAsync<JsonException>(() => application.ReadMetadataAsync(metadata.IngestionId, TestToken));
        await Assert.ThrowsAsync<JsonException>(() => application.OpenContentAsync(metadata.IngestionId, TestToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_uploads_publish_one_complete_pair(bool matching)
    {
        using var directory = new BronzeTestDirectory();
        var firstHost = Application(directory);
        var secondHost = Application(directory);
        var key = Guid.NewGuid().ToString();
        var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = 0;
        async Task Rendezvous(CancellationToken token)
        {
            if (Interlocked.Increment(ref readers) == 2)
            {
                bothReading.SetResult();
            }

            await bothReading.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }

        byte[] firstBytes = [1];
        byte[] secondBytes = matching ? [1] : [2];
        using var first = new OnFirstReadStream(firstBytes, Rendezvous);
        using var second = new OnFirstReadStream(secondBytes, Rendezvous);
        var firstRequest = firstHost.UploadAsync("sample.csv", key, first, null, TestToken);
        var secondRequest = secondHost.UploadAsync("sample.csv", key, second, null, TestToken);

        var outcomes = await Task.WhenAll(firstRequest, secondRequest);

        var winner = Assert.Single(outcomes, outcome => outcome.Outcome == BronzeOutcome.Created);
        var other = Assert.Single(outcomes, outcome => outcome.Outcome != BronzeOutcome.Created);
        Assert.Equal(matching ? BronzeOutcome.Replayed : BronzeOutcome.Conflict, other.Outcome);
        if (matching)
        {
            Assert.Equal(winner.Metadata, other.Metadata);
        }

        var committed = await ReadBytes(firstHost, winner.Metadata!.IngestionId);
        Assert.Equal(outcomes[0] == winner ? firstBytes : secondBytes, committed);
        Assert.Single(Directory.GetDirectories(Path.Combine(directory.Root, "committed")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "staging")));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("metadata")]
    [InlineData("cancel")]
    public async Task Unsuccessful_attempt_leaves_no_committed_data_and_can_retry(string failure)
    {
        using var directory = new BronzeTestDirectory();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var application = Application(directory);
        var key = Guid.NewGuid().ToString();
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes("fiscal-bronze-v1:" + key)));
        using var input = new OnFirstReadStream([1], token =>
        {
            if (failure == "cancel")
            {
                cancellation.Cancel();
                return Task.FromCanceled(token);
            }

            if (failure == "read")
            {
                return Task.FromException(new IOException("Synthetic read failure."));
            }

            var stage = Assert.Single(Directory.GetDirectories(Path.Combine(directory.Root, "staging")));
            Directory.CreateDirectory(Path.Combine(stage, "metadata.json"));
            return Task.CompletedTask;
        });

        var result = await Record.ExceptionAsync(() =>
            application.UploadAsync("sample.csv", key, input, null, cancellation.Token));

        Assert.NotNull(result);
        if (failure == "cancel")
        {
            Assert.IsAssignableFrom<OperationCanceledException>(result);
        }
        else
        {
            Assert.True(result is IOException or UnauthorizedAccessException, result.ToString());
        }

        Assert.Null(await application.ReadMetadataAsync(id, TestToken));
        Assert.Null(await application.OpenContentAsync(id, TestToken));
        if (failure != "metadata")
        {
            Assert.Empty(Directory.GetDirectories(Path.Combine(directory.Root, "staging")));
        }

        var retry = await Upload(application, key, [2]);
        Assert.Equal(BronzeOutcome.Created, retry.Outcome);
        Assert.Equal(id, retry.Metadata!.IngestionId);
        Assert.Equal(new byte[] { 2 }, await ReadBytes(application, id));
    }

    [Fact]
    public async Task Committed_directory_link_never_reads_or_writes_outside_the_root()
    {
        using var directory = new BronzeTestDirectory();
        using var outside = new BronzeTestDirectory();
        Directory.CreateDirectory(directory.Root);
        Directory.CreateDirectory(outside.Root);
        var sentinel = Path.Combine(outside.Root, "sentinel");
        await File.WriteAllBytesAsync(sentinel, [42], TestToken);
        var link = Path.Combine(directory.Root, "committed");
        await TestFilesystemLink.CreateDirectoryLinkAsync(link, outside.Root, TestToken);

        try
        {
            var application = Application(directory);
            await Assert.ThrowsAsync<IOException>(() => Upload(application, Guid.NewGuid().ToString(), [1]));
            await Assert.ThrowsAsync<IOException>(() => application.ReadMetadataAsync(new string('a', 64), TestToken));
            Assert.Equal(sentinel, Assert.Single(Directory.GetFileSystemEntries(outside.Root)));
            Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(sentinel, TestToken));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static BronzeIngestion Application(BronzeTestDirectory directory) =>
        new(new LocalBronzeStore(directory.Root), TimeProvider.System, 1024);

    private static async Task<BronzeUpload> Upload(BronzeIngestion application, string key, byte[] bytes)
    {
        using var body = new MemoryStream(bytes);
        return await application.UploadAsync("sample.csv", key, body, null, TestToken);
    }

    private static async Task<byte[]> ReadBytes(BronzeIngestion application, string id)
    {
        var content = Assert.IsType<BronzeContent>(await application.OpenContentAsync(id, TestToken));
        await using var stream = content.Stream;
        using var result = new MemoryStream();
        await stream.CopyToAsync(result, TestToken);
        return result.ToArray();
    }

    private sealed class OnFirstReadStream(byte[] content, Func<CancellationToken, Task> onRead) : MemoryStream(content)
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                await onRead(cancellationToken);
            }

            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
