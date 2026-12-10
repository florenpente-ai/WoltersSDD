using System.Security.Cryptography;
using System.Text;
using FiscalDataPlatform.Application.Bronze;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class BronzeIngestionTests
{
    private static readonly DateTimeOffset Timestamp = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("invoices.CSV", "\uFEFFid,total\r\n1,-1\r\n1,-1\r\n ", "csv")]
    [InlineData("invoices.json", "[{\"id\":1},{\"id\":1}, BROKEN ", "json")]
    [InlineData("empty.json", "", "json")]
    public async Task Upload_preserves_source_and_records_exact_metadata(string name, string text, string format)
    {
        var store = new MemoryBronzeStore();
        var useCase = new BronzeIngestion(store, new TestClock(), 1024);
        var bytes = Encoding.UTF8.GetBytes(text);
        using var source = new NonSeekableStream(bytes);
        var key = Guid.NewGuid().ToString();

        var result = await useCase.UploadAsync(name, key, source, null, TestToken);

        Assert.Equal(BronzeOutcome.Created, result.Outcome);
        var metadata = Assert.IsType<BronzeMetadata>(result.Metadata);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("fiscal-bronze-v1:" + key))),
            metadata.IngestionId);
        Assert.Equal(name, metadata.OriginalFileName);
        Assert.Equal(Timestamp, metadata.IngestedAtUtc);
        Assert.Equal(format, metadata.Format);
        Assert.Equal(bytes.Length, metadata.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), metadata.Sha256);
        Assert.Equal(metadata, await useCase.ReadMetadataAsync(metadata.IngestionId, TestToken));
        var content = Assert.IsType<BronzeContent>(await useCase.OpenContentAsync(metadata.IngestionId, TestToken));
        await using var saved = content.Stream;
        using var buffer = new MemoryStream();
        await saved.CopyToAsync(buffer, TestToken);
        Assert.Equal(bytes, buffer.ToArray());
    }

    [Theory]
    [InlineData("../bad.csv", BronzeOutcome.InvalidInput)]
    [InlineData("C:\\bad.csv", BronzeOutcome.InvalidInput)]
    [InlineData("bad\n.csv", BronzeOutcome.InvalidInput)]
    [InlineData(" spaces.csv", BronzeOutcome.InvalidInput)]
    [InlineData("data.exe", BronzeOutcome.UnsupportedFormat)]
    [InlineData("data", BronzeOutcome.UnsupportedFormat)]
    public async Task Invalid_names_are_rejected_before_publication(string name, BronzeOutcome expected)
    {
        var store = new MemoryBronzeStore();
        var useCase = new BronzeIngestion(store, new TestClock(), 10);
        var result = await useCase.UploadAsync(name, Guid.NewGuid().ToString(), Stream.Null, null, TestToken);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(0, store.PublishCalls);
        await Assert.ThrowsAsync<ArgumentException>(() => useCase.OpenContentAsync("../other", TestToken));
    }

    [Fact]
    public async Task Only_uploads_at_or_below_the_limit_can_publish()
    {
        var store = new MemoryBronzeStore();
        var useCase = new BronzeIngestion(store, new TestClock(), 1024);
        using var exact = new NonSeekableStream(new byte[1024]);
        using var oversized = new NonSeekableStream(new byte[1025]);
        Assert.Equal(BronzeOutcome.Created,
            (await useCase.UploadAsync("exact.csv", Guid.NewGuid().ToString(), exact, null, TestToken)).Outcome);
        Assert.Equal(BronzeOutcome.TooLarge,
            (await useCase.UploadAsync("big.csv", Guid.NewGuid().ToString(), oversized, null, TestToken)).Outcome);
        Assert.Equal(BronzeOutcome.TooLarge,
            (await useCase.UploadAsync("big.csv", Guid.NewGuid().ToString(), Stream.Null, 1025, TestToken)).Outcome);
        Assert.Single(store.Entries);
        Assert.Equal(2, store.PublishCalls);
    }

    [Fact]
    public async Task Retry_preserves_metadata_and_content_for_the_winning_upload()
    {
        var store = new MemoryBronzeStore();
        var clock = new TestClock();
        var useCase = new BronzeIngestion(store, clock, 1024);
        var key = Guid.NewGuid().ToString();
        var first = await Upload("a.csv", key, [1]);
        clock.Now = Timestamp.AddHours(1);
        var replay = await Upload("a.csv", key.ToUpperInvariant(), [1]);
        var other = await Upload("a.csv", Guid.NewGuid().ToString(), [1]);

        Assert.Equal(BronzeOutcome.Replayed, replay.Outcome);
        Assert.Equal(first.Metadata, replay.Metadata);
        Assert.NotEqual(first.Metadata!.IngestionId, other.Metadata!.IngestionId);
        Assert.Equal(first.Metadata.Sha256, other.Metadata.Sha256);
        Assert.Equal(BronzeOutcome.Conflict, (await Upload("b.csv", key, [1])).Outcome);
        Assert.Equal(BronzeOutcome.Conflict, (await Upload("a.csv", key, [2])).Outcome);
        Assert.Equal(new byte[] { 1 }, store.Entries[first.Metadata.IngestionId].Bytes);

        async Task<BronzeUpload> Upload(string name, string importKey, byte[] bytes)
        {
            using var source = new MemoryStream(bytes);
            return await useCase.UploadAsync(name, importKey, source, null, TestToken);
        }
    }

    [Fact]
    public async Task Cancellation_during_copy_does_not_publish()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var input = new CancelingStream(cancellation);
        var store = new MemoryBronzeStore();
        var useCase = new BronzeIngestion(store, new TestClock(), 1024);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            useCase.UploadAsync("a.csv", Guid.NewGuid().ToString(), input, null, cancellation.Token));

        Assert.Equal(cancellation.Token, input.ObservedToken);
        Assert.Empty(store.Entries);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Timestamp;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    }

    private sealed class CancelingStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public CancellationToken ObservedToken { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObservedToken = cancellationToken;
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
    }

    private sealed class MemoryBronzeStore : IBronzeStore
    {
        public Dictionary<string, (BronzeEntry Entry, byte[] Bytes)> Entries { get; } = new();
        public int PublishCalls { get; private set; }

        public async Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken)
        {
            PublishCalls++;
            using var stream = new MemoryStream();
            var attempt = await write(stream, cancellationToken);
            return Entries.TryAdd(ingestionId, (attempt, stream.ToArray()))
                ? new(attempt, null)
                : new(attempt, Entries[ingestionId].Entry);
        }

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult(Entries.GetValueOrDefault(ingestionId).Entry?.Metadata);

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult(Entries.TryGetValue(ingestionId, out var item)
                ? new BronzeContent(item.Entry.Metadata, new MemoryStream(item.Bytes))
                : null);
    }
}
