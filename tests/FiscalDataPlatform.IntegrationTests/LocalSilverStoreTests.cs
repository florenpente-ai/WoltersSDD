using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Silver;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class LocalSilverStoreTests
{
    private static readonly string Id = new('a', 64);
    private static readonly string Hash = new('b', 64);
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopen_reads_a_complete_result_and_never_exposes_unpublished_temporary_files(bool completed)
    {
        using var silver = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        var store = new LocalSilverStore(silver.Root, bronze.Root);
        var directory = Directory.CreateDirectory(Path.Combine(silver.Root, Id));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".abandoned.tmp"), "partial", TestToken);
        Assert.Null(await store.ReadAsync(Id, TestToken));
        var result = completed ? Completed(Hash) : new SilverResult(Id, "v1", Hash, "json",
            SilverResult.DocumentRejected, DocumentReason: "invalid_json_syntax");
        Assert.True((await store.PublishAsync(result, TestToken)).Created);

        var reopened = new LocalSilverStore(silver.Root, bronze.Root);
        var saved = Assert.IsType<SilverResult>(await reopened.ReadAsync(Id, TestToken));
        Assert.Equal(result.IngestionId, saved.IngestionId);
        Assert.Equal(result.RulesVersion, saved.RulesVersion);
        Assert.Equal(result.SourceSha256, saved.SourceSha256);
        Assert.Equal(result.Counts, saved.Counts);
        Assert.Equal(result.DocumentReason, saved.DocumentReason);
        Assert.True(File.Exists(Path.Combine(directory.FullName, ".abandoned.tmp")));
    }

    [Fact]
    public async Task Concurrent_instances_publish_one_winner_without_overwriting()
    {
        using var silver = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        var first = new LocalSilverStore(silver.Root, bronze.Root);
        var second = new LocalSilverStore(silver.Root, bronze.Root);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<SilverPublication> Publish(LocalSilverStore store, string hash)
        {
            await start.Task.WaitAsync(TestToken);
            return await store.PublishAsync(Completed(hash), TestToken);
        }

        var tryFirst = Publish(first, Hash);
        var trySecond = Publish(second, new string('c', 64));
        start.SetResult();
        var publications = await Task.WhenAll(tryFirst, trySecond);

        var winner = Assert.Single(publications, publication => publication.Created);
        Assert.All(publications, publication => Assert.Equal(winner.Result.SourceSha256, publication.Result.SourceSha256));
        Assert.Equal(winner.Result.SourceSha256, (await first.ReadAsync(Id, TestToken))!.SourceSha256);
        Assert.Single(Directory.GetFiles(Path.Combine(silver.Root, Id)));
    }

    [Fact]
    public async Task Failed_move_and_cancellation_leave_no_result_and_allow_retry()
    {
        using var silver = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        var store = new LocalSilverStore(silver.Root, bronze.Root);
        var directory = Path.Combine(silver.Root, Id);
        var target = Path.Combine(directory, "v1.json");
        Directory.CreateDirectory(target);

        var failure = await Record.ExceptionAsync(() => store.PublishAsync(Completed(Hash), TestToken));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(directory));
        Directory.Delete(target);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.PublishAsync(Completed(Hash), canceled.Token));
        Assert.Null(await store.ReadAsync(Id, TestToken));
        Assert.True((await store.PublishAsync(Completed(Hash), TestToken)).Created);
    }

    [Fact]
    public void Storage_roots_cannot_overlap_in_either_direction()
    {
        using var root = new BronzeTestDirectory();
        var nested = Path.Combine(root.Root, "silver");
        Assert.Throws<ArgumentException>(() => new LocalSilverStore(nested, root.Root));
        Assert.Throws<ArgumentException>(() => new LocalSilverStore(root.Root, nested));
        Assert.Throws<ArgumentException>(() => new LocalSilverStore(root.Root, root.Root));
        Assert.False(Directory.Exists(root.Root));
    }

    [Fact]
    public async Task Storage_link_cannot_read_or_publish_outside_Silver()
    {
        using var silver = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        using var outside = new BronzeTestDirectory();
        Directory.CreateDirectory(silver.Root);
        Directory.CreateDirectory(outside.Root);
        var sentinel = Path.Combine(outside.Root, "v1.json");
        await File.WriteAllTextAsync(sentinel, "synthetic outside sentinel", TestToken);
        var link = Path.Combine(silver.Root, Id);
        await TestFilesystemLink.CreateDirectoryLinkAsync(link, outside.Root, TestToken);
        try
        {
            var store = new LocalSilverStore(silver.Root, bronze.Root);
            await Assert.ThrowsAsync<IOException>(() => store.ReadAsync(Id, TestToken));
            await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(Completed(Hash), TestToken));
            Assert.Equal(sentinel, Assert.Single(Directory.GetFileSystemEntries(outside.Root)));
            Assert.Equal("synthetic outside sentinel", await File.ReadAllTextAsync(sentinel, TestToken));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static SilverResult Completed(string hash) =>
        new(Id, "v1", hash, "json", SilverResult.Completed, new(0, 0, 0, 0), [], [], []);
}
