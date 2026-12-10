using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Pipeline;
using FiscalDataPlatform.Application.Silver;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class PipelineOrchestratorTests
{
    private static readonly string First = new('a', 64);
    private static readonly string Second = new('b', 64);
    private static readonly string Third = new('c', 64);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Processes_multiple_ingestions_and_includes_document_rejection_in_Gold_quality()
    {
        using var fixture = new Fixture();
        fixture.Bronze.Put(First, "[");
        fixture.Bronze.Put(Second, "[]");

        var result = await fixture.Run([Second, First], Token);

        Assert.Equal("completed", result.Status);
        Assert.Equal([Second, First], result.Activities.Take(2).Select(activity => activity.IngestionId));
        Assert.Collection(result.Activities,
            activity => AssertSilverCompleted(activity, Second, SilverResult.Completed),
            activity => AssertSilverCompleted(activity, First, SilverResult.DocumentRejected),
            activity =>
            {
                Assert.Equal(PipelineActivityTypes.Gold, activity.Type);
                Assert.Equal(PipelineActivityStatuses.Completed, activity.Status);
            });
        Assert.Equal(2, result.GoldReference!.SourceCount);
        Assert.All(result.Activities, activity =>
            Assert.Equal(PipelinePublicationDispositions.Published, activity.PublicationDisposition));
        var snapshot = fixture.SnapshotStore.Snapshot;
        Assert.NotNull(snapshot);
        Assert.Equal([First, Second], snapshot.Sources.Select(source => source.IngestionId));
        Assert.Equal(new GoldSourceCounts(2, 1, 1), snapshot.Quality.Sources);
        Assert.Equal(new GoldReasonCount("invalid_json_syntax", 1), Assert.Single(snapshot.Quality.DocumentRejectionReasons));
    }

    [Fact]
    public async Task Recognized_missing_source_fails_its_activity_continues_independent_Silver_and_blocks_Gold()
    {
        using var fixture = new Fixture();
        fixture.Bronze.Put(Second, "[]");

        var result = await fixture.Run([First, Second], Token);

        Assert.Equal("failed", result.Status);
        Assert.Equal(PipelineFailureCodes.BronzeIngestionNotFound, result.Activities[0].FailureCode);
        AssertSilverCompleted(result.Activities[1], Second, SilverResult.Completed);
        Assert.Equal(PipelineActivityStatuses.Blocked, result.Activities[2].Status);
        Assert.Null(result.Activities[2].FailureCode);
        Assert.Null(result.Activities[0].PublicationDisposition);
        Assert.Null(result.Activities[2].PublicationDisposition);
        Assert.Null(result.GoldReference);
        Assert.Null(fixture.SnapshotStore.Snapshot);
    }

    [Fact]
    public async Task Replay_after_partial_Silver_progress_reuses_committed_results_and_processes_missing_inputs()
    {
        using var fixture = new Fixture();
        fixture.Bronze.Put(First, "[]");
        fixture.Bronze.Put(Third, "[]");

        var firstRun = await fixture.Run([First, Second, Third], Token);
        Assert.Equal("failed", firstRun.Status);
        Assert.Equal(1, fixture.Results.PublishCount(First));
        Assert.Equal(0, fixture.Results.PublishCount(Second));
        Assert.Equal(1, fixture.Results.PublishCount(Third));
        Assert.Null(fixture.SnapshotStore.Snapshot);

        fixture.Bronze.Put(Second, "[]");
        var replay = await fixture.Run([First, Second, Third], Token);

        Assert.Equal("completed", replay.Status);
        Assert.Equal([First, Second, Third], replay.Activities.Take(3).Select(activity => activity.IngestionId));
        Assert.All(replay.Activities.Take(3), activity => Assert.Equal(PipelineActivityStatuses.Completed, activity.Status));
        Assert.Equal(["replayed", "published", "replayed", "published"],
            replay.Activities.Select(activity => activity.PublicationDisposition));
        Assert.Equal(1, fixture.Results.PublishCount(First));
        Assert.Equal(1, fixture.Results.PublishCount(Second));
        Assert.Equal(1, fixture.Results.PublishCount(Third));
        Assert.Equal(3, replay.GoldReference!.SourceCount);
    }

    [Fact]
    public async Task Replay_after_Gold_failure_before_publication_reuses_Silver_and_publishes_once()
    {
        using var fixture = new Fixture();
        fixture.Bronze.Put(First, "[]");
        fixture.SnapshotStore.BeforePublish = _ => throw new IOException("private storage detail");

        var failure = await Assert.ThrowsAsync<PipelineActivityException>(() => fixture.Run([First], Token));

        Assert.Equal(PipelineActivityTypes.Gold, failure.ActivityType);
        Assert.Equal(1, fixture.Results.PublishCount(First));
        fixture.SnapshotStore.BeforePublish = null;

        var retry = await fixture.Run([First], Token);

        Assert.Equal("completed", retry.Status);
        Assert.Equal(["replayed", "published"], retry.Activities.Select(activity => activity.PublicationDisposition));
        Assert.Equal(1, fixture.Results.PublishCount(First));
        Assert.Equal(2, fixture.SnapshotStore.PublishCalls);
        Assert.NotNull(fixture.SnapshotStore.Snapshot);
    }

    [Fact]
    public async Task Replay_after_Gold_commit_with_lost_response_returns_same_snapshot_without_republication()
    {
        using var fixture = new Fixture();
        fixture.Bronze.Put(First, "[]");
        fixture.SnapshotStore.CommitThenThrow = true;

        var failure = await Assert.ThrowsAsync<PipelineActivityException>(() => fixture.Run([First], Token));

        Assert.Equal(PipelineActivityTypes.Gold, failure.ActivityType);
        var committed = fixture.SnapshotStore.Snapshot!;
        var retry = await fixture.Run([First], Token);

        Assert.Equal("completed", retry.Status);
        Assert.Equal(committed.Summary.SnapshotId, retry.GoldReference!.SnapshotId);
        Assert.All(retry.Activities, activity =>
            Assert.Equal(PipelinePublicationDispositions.Replayed, activity.PublicationDisposition));
        Assert.Equal(1, fixture.Results.PublishCount(First));
        Assert.Equal(1, fixture.SnapshotStore.PublishCalls);
    }

    [Fact]
    public async Task Unexpected_Silver_exception_is_wrapped_with_safe_activity_type_and_preserved_inner_exception()
    {
        using var fixture = new Fixture();
        fixture.Bronze.OpenFailure = new IOException("private storage detail");

        var failure = await Assert.ThrowsAsync<PipelineActivityException>(() => fixture.Run([First], Token));

        Assert.Equal(PipelineActivityTypes.Silver, failure.ActivityType);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.DoesNotContain("private storage detail", failure.Message);
        Assert.Null(fixture.SnapshotStore.Snapshot);
    }

    [Fact]
    public async Task Cancellation_propagates_without_becoming_an_activity_exception()
    {
        using var fixture = new Fixture();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Run([First], canceled.Token));
        Assert.Null(fixture.SnapshotStore.Snapshot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(101)]
    public void Request_rejects_missing_empty_or_excessive_selection(int? count)
    {
        if (count is null)
        {
            Assert.Throws<ArgumentException>(() => PipelineRequest.Create(null));
        }
        else if (count == 0)
        {
            Assert.Throws<ArgumentException>(() => PipelineRequest.Create([]));
        }
        else
        {
            Assert.Throws<GoldLimitExceededException>(() => PipelineRequest.Create(
                Enumerable.Range(0, count.Value).Select(index => index.ToString("x64")).ToArray()));
        }
    }

    [Fact]
    public void Request_rejects_malformed_and_duplicate_ids()
    {
        Assert.Throws<ArgumentException>(() => PipelineRequest.Create(["bad"]));
        Assert.Throws<ArgumentException>(() => PipelineRequest.Create([null]));
        Assert.Throws<ArgumentException>(() => PipelineRequest.Create([First.ToUpperInvariant()]));
        Assert.Throws<ArgumentException>(() => PipelineRequest.Create([First, First]));
    }

    private static void AssertSilverCompleted(PipelineActivity activity, string id, string businessStatus)
    {
        Assert.Equal($"silver:{id}", activity.Name);
        Assert.Equal(PipelineActivityTypes.Silver, activity.Type);
        Assert.Equal(PipelineActivityStatuses.Completed, activity.Status);
        Assert.Equal(id, activity.IngestionId);
        Assert.Equal(new SilverPipelineReference(id, SilverResult.CurrentRulesVersion), activity.SilverResultReference);
        Assert.Equal(businessStatus, activity.SilverBusinessStatus);
        Assert.Null(activity.FailureCode);
    }

    private sealed class Fixture : IDisposable
    {
        public readonly TestBronzeStore Bronze = new();
        public readonly TestSilverStore Results = new();
        public readonly TestSnapshotStore SnapshotStore = new();
        private readonly SilverProcessor _silver;
        private readonly GoldProcessor _gold;
        private readonly PipelineOrchestrator _pipeline;

        public Fixture()
        {
            var ingestion = new BronzeIngestion(Bronze, TimeProvider.System, 1024 * 1024);
            _silver = new SilverProcessor(ingestion, Results);
            _gold = new GoldProcessor(Results, SnapshotStore);
            _pipeline = new(_silver, _gold);
        }

        public Task<PipelineExecution> Run(IReadOnlyList<string?> ids, CancellationToken token = default) =>
            _pipeline.ExecuteAsync(PipelineRequest.Create(ids), "correlation-test", token == default ? Token : token);

        public void Dispose()
        {
            _silver.Dispose();
            _gold.Dispose();
        }
    }

    private sealed class TestBronzeStore : IBronzeStore
    {
        private readonly Dictionary<string, (BronzeMetadata Metadata, byte[] Bytes)> _sources = new(StringComparer.Ordinal);
        public Exception? OpenFailure { get; set; }

        public void Put(string id, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            var metadata = new BronzeMetadata(id, "synthetic.json", DateTimeOffset.UnixEpoch, "json", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)));
            _sources[id] = (metadata, bytes);
        }

        public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OpenFailure is { } failure)
            {
                throw failure;
            }

            if (!_sources.TryGetValue(ingestionId, out var source))
            {
                return Task.FromResult<BronzeContent?>(null);
            }

            return Task.FromResult<BronzeContent?>(new(source.Metadata,
                new MemoryStream(source.Bytes, writable: false)));
        }

        public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult(_sources.TryGetValue(ingestionId, out var source) ? source.Metadata : null);

        public Task<BronzePublication> PublishAsync(string ingestionId,
            Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TestSilverStore : ISilverResultStore, IGoldSilverSource
    {
        private readonly Dictionary<string, SilverResult> _results = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _publishCounts = new(StringComparer.Ordinal);

        public int PublishCount(string id) => _publishCounts.GetValueOrDefault(id);

        public Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken cancellationToken) =>
            Task.FromResult(_results.GetValueOrDefault(ingestionId));

        public Task<SilverPublication> PublishAsync(SilverResult result, CancellationToken cancellationToken)
        {
            _publishCounts[result.IngestionId] = PublishCount(result.IngestionId) + 1;
            if (_results.TryGetValue(result.IngestionId, out var existing))
            {
                return Task.FromResult(new SilverPublication(existing, false));
            }

            _results.Add(result.IngestionId, result);
            return Task.FromResult(new SilverPublication(result, true));
        }

        public Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken)
        {
            if (!_results.TryGetValue(ingestionId, out var result) || result.RulesVersion != rulesVersion)
            {
                return Task.FromResult<GoldSource?>(null);
            }

            var reasons = result.Rejected?.SelectMany(item => item.Reasons)
                .GroupBy(reason => reason.Code, StringComparer.Ordinal)
                .Select(group => new GoldReasonCount(group.Key, group.Count())).ToArray() ?? [];
            var resultSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(result))));
            return Task.FromResult<GoldSource?>(new(new(result.IngestionId, result.RulesVersion, resultSha,
                result.SourceSha256, result.SourceFormat), result.Counts, result.Accepted ?? [], reasons, result.DocumentReason));
        }
    }

    private sealed class TestSnapshotStore : IGoldSnapshotStore
    {
        public GoldSnapshot? Snapshot { get; private set; }
        public int PublishCalls { get; private set; }
        public bool CommitThenThrow { get; set; }
        public Action<GoldSnapshot>? BeforePublish { get; set; }

        public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken) =>
            Task.FromResult(Snapshot?.Summary.SnapshotId == snapshotId ? Snapshot : null);

        public Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken)
        {
            PublishCalls++;
            BeforePublish?.Invoke(snapshot);
            if (Snapshot is { } existing)
            {
                return Task.FromResult(new GoldPublication(existing, false));
            }

            Snapshot = snapshot;
            if (CommitThenThrow)
            {
                CommitThenThrow = false;
                throw new IOException("private response loss detail");
            }

            return Task.FromResult(new GoldPublication(snapshot, true));
        }
    }
}
