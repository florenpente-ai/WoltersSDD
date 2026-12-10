using FiscalDataPlatform.Application.Bronze;

namespace FiscalDataPlatform.Application.Gold;

public sealed class GoldProcessor(IGoldSilverSource silver, IGoldSnapshotStore snapshots) : IDisposable
{
    private readonly SemaphoreSlim _generation = new(1, 1);

    public async Task<GoldProcessing> ProcessAsync(GoldManifest manifest, CancellationToken token)
    {
        await _generation.WaitAsync(token);
        try
        {
            var sources = new List<GoldSource>(manifest.IngestionIds.Count);
            var remainingRows = GoldManifest.MaxSilverRows;
            foreach (var ingestionId in manifest.IngestionIds)
            {
                token.ThrowIfCancellationRequested();
                var result = await silver.ReadCommittedAsync(ingestionId, manifest.SilverRulesVersion, token);
                if (result is null)
                {
                    return new(GoldOutcome.SourceNotFound);
                }

                if (result.Reference.IngestionId != ingestionId || result.Reference.RulesVersion != manifest.SilverRulesVersion)
                {
                    throw new IOException("Unexpected Gold source identity.");
                }

                remainingRows -= result.Counts?.Total ?? 0;
                if (remainingRows < 0)
                {
                    return new(GoldOutcome.LimitExceeded);
                }

                sources.Add(result);
            }

            var existing = await snapshots.ReadAsync(manifest.SnapshotId, token);
            if (existing is not null)
            {
                return GetOutcome(existing, manifest, sources, created: false, token);
            }

            var snapshot = GoldCalculation.Build(manifest, sources, token);
            var publication = await snapshots.PublishAsync(snapshot, token);
            return GetOutcome(publication.Snapshot, manifest, sources, publication.Created, token);
        }
        catch (GoldLimitExceededException)
        {
            return new(GoldOutcome.LimitExceeded);
        }
        finally
        {
            _generation.Release();
        }
    }

    public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken token) =>
        BronzeIngestion.IsIngestionId(snapshotId)
            ? snapshots.ReadAsync(snapshotId, token)
            : throw new ArgumentException("Invalid snapshot ID.", nameof(snapshotId));

    public void Dispose() => _generation.Dispose();

    private static GoldProcessing GetOutcome(GoldSnapshot snapshot, GoldManifest manifest,
        List<GoldSource> sources, bool created, CancellationToken token)
    {
        var summary = snapshot.Summary;
        if (summary.SnapshotId != manifest.SnapshotId || summary.GoldRulesVersion != manifest.GoldRulesVersion
            || summary.SilverRulesVersion != manifest.SilverRulesVersion || summary.SourceCount != sources.Count
            || !snapshot.Sources.SequenceEqual(sources.Select(source => source.Reference)))
        {
            throw new IOException("The committed Gold snapshot does not match the requested sources.");
        }

        token.ThrowIfCancellationRequested();
        return new(created ? GoldOutcome.Published : GoldOutcome.Replayed, summary);
    }
}
