using System.Security.Cryptography;
using System.Text.Json;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Silver;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class GoldSilverSourceTests
{
    private static readonly string Id = new('a', 64);
    private static readonly string Hash = new('b', 64);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_only_selected_committed_version_and_fingerprints_exact_bytes()
    {
        using var root = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        var store = new LocalSilverStore(root.Root, bronze.Root);
        var directory = Directory.CreateDirectory(Path.Combine(root.Root, Id)).FullName;
        var other = Path.Combine(directory, "v2.json");
        var staged = Path.Combine(directory, ".v1.tmp");
        var newer = SerializeOtherVersion(Id, Hash);
        await File.WriteAllBytesAsync(other, newer, Token);
        await File.WriteAllTextAsync(staged, "staged result", Token);
        Assert.Null(await store.ReadCommittedAsync(Id, "v1", Token));

        await store.PublishAsync(new(Id, "v1", Hash, "json", SilverResult.Completed, new(1, 0, 0, 1),
            [], [], [new(1, new(JsonElement: "{}"), [new("invalid_amount"), new("invalid_amount"), new("required_field")])]), Token);
        var selected = Path.Combine(directory, "v1.json");
        var bytes = await File.ReadAllBytesAsync(selected, Token);
        var result = Assert.IsType<GoldSource>(await store.ReadCommittedAsync(Id, "v1", Token));
        Assert.Equal(new GoldSourceReference(Id, "v1", Convert.ToHexStringLower(SHA256.HashData(bytes)), Hash, "json"), result.Reference);
        Assert.Equal(new SilverCounts(1, 0, 0, 1), result.Counts);
        Assert.Equal([new GoldReasonCount("invalid_amount", 1), new GoldReasonCount("required_field", 1)], result.RejectionReasons);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(selected, Token));
        Assert.Equal(newer, await File.ReadAllBytesAsync(other, Token));
        Assert.Equal("staged result", await File.ReadAllTextAsync(staged, Token));
    }

    [Fact]
    public async Task Refuses_malformed_inconsistent_or_oversized_results_and_observes_cancellation()
    {
        using var root = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        var store = new LocalSilverStore(root.Root, bronze.Root);
        var target = Path.Combine(root.Root, Id, "v1.json");
        await store.PublishAsync(new(Id, "v1", Hash, "json", SilverResult.Completed, new(1, 0, 1, 0),
            [], [new(1, 2)], []), Token);
        await Assert.ThrowsAsync<IOException>(() => store.ReadCommittedAsync(Id, "v1", Token));

        await File.WriteAllTextAsync(target, "{", Token);
        await Assert.ThrowsAsync<JsonException>(() => store.ReadCommittedAsync(Id, "v1", Token));
        using (var stream = File.OpenWrite(target))
        {
            stream.SetLength(GoldManifest.MaxSilverResultBytes + 1);
        }

        await Assert.ThrowsAsync<GoldLimitExceededException>(() => store.ReadCommittedAsync(Id, "v1", Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadCommittedAsync(Id, "v1", new(true)));
    }

    [Fact]
    public async Task Refuses_linked_source_directory()
    {
        using var root = new BronzeTestDirectory();
        using var bronze = new BronzeTestDirectory();
        using var outside = new BronzeTestDirectory();
        Directory.CreateDirectory(root.Root);
        Directory.CreateDirectory(outside.Root);
        var link = Path.Combine(root.Root, Id);
        await TestFilesystemLink.CreateDirectoryLinkAsync(link, outside.Root, Token);
        try
        {
            var store = new LocalSilverStore(root.Root, bronze.Root);
            await Assert.ThrowsAsync<IOException>(() => store.ReadCommittedAsync(Id, "v1", Token));
            Assert.Empty(Directory.GetFileSystemEntries(outside.Root));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static byte[] SerializeOtherVersion(string id, string hash) =>
        JsonSerializer.SerializeToUtf8Bytes(new SilverResult(id, "v2", hash, "json", SilverResult.DocumentRejected,
            DocumentReason: "invalid_json_syntax"), JsonSerializerOptions.Web);
}
