using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Gold;
using FiscalDataPlatform.Infrastructure.Silver;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class LocalGoldStoreTests
{
    private static readonly string Id = new('a', 64);
    private static readonly GoldManifest Manifest = GoldManifest.Create("v1", "v1", [Id]);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rebuild_has_identical_bytes_and_replay_verifies_provenance_after_restart()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        using var gold = new BronzeTestDirectory();
        using var rebuilt = new BronzeTestDirectory();
        var source = new LocalSilverStore(silver.Root, bronze.Root);
        await source.PublishAsync(Completed(), Token);
        var store = new LocalGoldStore(gold.Root, bronze.Root, silver.Root);
        var target = Target(gold.Root);
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".previous.tmp"), "staged", Token);
        Assert.Null(await store.ReadAsync(Manifest.SnapshotId, Token));

        using (var processor = new GoldProcessor(source, store))
        {
            Assert.Equal(GoldOutcome.Published, (await processor.ProcessAsync(Manifest, Token)).Outcome);
        }

        using var reopened = new GoldProcessor(source, new LocalGoldStore(gold.Root, bronze.Root, silver.Root));
        Assert.Equal(GoldOutcome.Replayed, (await reopened.ProcessAsync(Manifest, Token)).Outcome);
        var original = Assert.IsType<GoldSnapshot>(await reopened.ReadAsync(Manifest.SnapshotId, Token));
        var lineage = Assert.Single(original.Lineage);
        Assert.Equal(new GoldRecordReference(Id, 1), lineage.Source);
        Assert.Equal(GoldDecision.Included, lineage.Decision);
        Assert.Equal(new string('b', 64), Assert.Single(original.Sources).SourceSha256);

        var bytes = await File.ReadAllBytesAsync(target, Token);
        using var rebuild = new GoldProcessor(source, new LocalGoldStore(rebuilt.Root, bronze.Root, silver.Root));
        Assert.Equal(GoldOutcome.Published, (await rebuild.ProcessAsync(Manifest, Token)).Outcome);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Target(rebuilt.Root), Token));

        var silverPath = Path.Combine(silver.Root, Id, "v1.json");
        await File.AppendAllTextAsync(silverPath, " ", Token);
        await Assert.ThrowsAsync<IOException>(() => reopened.ProcessAsync(Manifest, Token));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(target, Token));
        File.Delete(silverPath);
        Assert.Equal(original.Summary, (await reopened.ReadAsync(Manifest.SnapshotId, Token))?.Summary);
    }

    [Fact]
    public async Task Failed_publication_cleans_owned_staging_and_allows_same_snapshot_retry()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        using var gold = new BronzeTestDirectory();
        using var seed = new BronzeTestDirectory();
        var source = new LocalSilverStore(silver.Root, bronze.Root);
        await source.PublishAsync(Completed(), Token);
        using var processor = new GoldProcessor(source, new LocalGoldStore(seed.Root, bronze.Root, silver.Root));
        await processor.ProcessAsync(Manifest, Token);
        var snapshot = (await processor.ReadAsync(Manifest.SnapshotId, Token))!;
        var store = new LocalGoldStore(gold.Root, bronze.Root, silver.Root);
        var target = Target(gold.Root);
        Directory.CreateDirectory(target);

        var fault = await Record.ExceptionAsync(() => store.PublishAsync(snapshot, Token));
        Assert.True(fault is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!));
        Directory.Delete(target);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.PublishAsync(snapshot, new(true)));
        Assert.Null(await store.ReadAsync(Manifest.SnapshotId, Token));
        Assert.True((await store.PublishAsync(snapshot, Token)).Created);
        Assert.Equal(snapshot.Summary, (await store.ReadAsync(Manifest.SnapshotId, Token))?.Summary);
    }

    [Fact]
    public async Task Cancellation_while_writing_staging_leaves_no_visible_snapshot_and_allows_retry()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        using var gold = new BronzeTestDirectory();
        using var seed = new BronzeTestDirectory();
        var source = new LocalSilverStore(silver.Root, bronze.Root);
        await source.PublishAsync(Completed(), Token);
        using var processor = new GoldProcessor(source, new LocalGoldStore(seed.Root, bronze.Root, silver.Root));
        await processor.ProcessAsync(Manifest, Token);
        var snapshot = Assert.IsType<GoldSnapshot>(await processor.ReadAsync(Manifest.SnapshotId, Token));
        var store = new LocalGoldStore(gold.Root, bronze.Root, silver.Root);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var partialWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var publication = store.PublishAsync(snapshot, async (stream, token) =>
        {
            await stream.WriteAsync("{"u8.ToArray(), token);
            await stream.FlushAsync(token);
            partialWrite.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, abort.Token);

        try
        {
            await partialWrite.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Target(gold.Root))!, "*.tmp"));
            Assert.Null(await store.ReadAsync(Manifest.SnapshotId, Token));
        }
        finally
        {
            await abort.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        }

        Assert.Null(await store.ReadAsync(Manifest.SnapshotId, Token));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Target(gold.Root))!));
        Assert.True((await store.PublishAsync(snapshot, Token)).Created);
        Assert.Equal(snapshot.Summary, (await store.ReadAsync(Manifest.SnapshotId, Token))?.Summary);
    }

    [Fact]
    public async Task Two_staged_writers_return_the_same_committed_snapshot()
    {
        using var bronze = new BronzeTestDirectory();
        using var silver = new BronzeTestDirectory();
        using var gold = new BronzeTestDirectory();
        using var seed = new BronzeTestDirectory();
        var source = new LocalSilverStore(silver.Root, bronze.Root);
        await source.PublishAsync(Completed(), Token);
        using var processor = new GoldProcessor(source, new LocalGoldStore(seed.Root, bronze.Root, silver.Root));
        await processor.ProcessAsync(Manifest, Token);
        var snapshot = Assert.IsType<GoldSnapshot>(await processor.ReadAsync(Manifest.SnapshotId, Token));
        var bytes = await File.ReadAllBytesAsync(Target(seed.Root), Token);
        var bothStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stagedCount = 0;
        var first = new LocalGoldStore(gold.Root, bronze.Root, silver.Root);
        var second = new LocalGoldStore(gold.Root, bronze.Root, silver.Root);

        var results = await Task.WhenAll(first.PublishAsync(snapshot, StageAsync, Token),
            second.PublishAsync(snapshot, StageAsync, Token));

        Assert.Single(results, result => result.Created);
        Assert.All(results, result => Assert.Equal(snapshot.Summary, result.Snapshot.Summary));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Target(gold.Root), Token));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Target(gold.Root))!));

        async Task StageAsync(FileStream stream, CancellationToken token)
        {
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);
            if (Interlocked.Increment(ref stagedCount) == 2)
            {
                bothStaged.SetResult();
            }

            await bothStaged.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    [Fact]
    public async Task Rejects_overlapping_roots_and_does_not_follow_links()
    {
        using var roots = new BronzeTestDirectory();
        using var outside = new BronzeTestDirectory();
        var bronze = Path.Combine(roots.Root, "bronze");
        var silver = Path.Combine(roots.Root, "silver");
        var gold = Path.Combine(roots.Root, "gold");
        Assert.Throws<ArgumentException>(() => new LocalGoldStore(roots.Root, bronze, silver));
        Assert.Throws<ArgumentException>(() => new LocalGoldStore(Path.Combine(silver, "nested"), bronze, silver));
        Assert.Throws<ArgumentException>(() => new LocalGoldStore(bronze, bronze, silver));
        Directory.CreateDirectory(gold);
        Directory.CreateDirectory(outside.Root);
        var link = Path.Combine(gold, "v1");
        await TestFilesystemLink.CreateDirectoryLinkAsync(link, outside.Root, Token);
        try
        {
            var store = new LocalGoldStore(gold, bronze, silver);
            await Assert.ThrowsAsync<IOException>(() => store.ReadAsync(Manifest.SnapshotId, Token));
            Assert.Empty(Directory.GetFileSystemEntries(outside.Root));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static string Target(string root) => Path.Combine(root, "v1", Manifest.SnapshotId + ".json");

    private static SilverResult Completed() =>
        new(Id, "v1", new string('b', 64), "json", SilverResult.Completed, new(1, 1, 0, 0),
            [new(1, new("invoice", new(2026, 12, 1), "customer", "EUR", 0.10m, 0.02m, 0.12m))], [], []);
}
