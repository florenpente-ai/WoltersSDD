using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Infrastructure.Gold;

namespace FiscalDataPlatform.Infrastructure.Blob;

public sealed class BlobGoldStore(AzuriteStorage storage) : IGoldSnapshotStore
{
    public async Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken)
    {
        var blob = await storage.Gold.GetBlobAsync(Key(snapshotId), cancellationToken);
        var download = await PrivateBlobContainer.DownloadAsync(blob, cancellationToken);

        if (download is null)
        {
            return null;
        }
        await using var content = download.Content;

        return await GoldStorageFormat.ReadAsync(content, snapshotId, cancellationToken);
    }

    public async Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = snapshot.Summary.SnapshotId;
        GoldStorageFormat.Validate(snapshot, id);
        
        var key = Key(id);
        await using var staging = new BlobStaging();
        await JsonSerializer.SerializeAsync(staging.Content, snapshot, GoldStorageFormat.JsonOptions, cancellationToken);
        var blob = await storage.Gold.GetBlobAsync(key, cancellationToken);
        
        if (await PrivateBlobContainer.TryPublishAsync(blob, staging.Content, "application/json", null, cancellationToken))
        {
            return new(snapshot, true);
        }

        var winner = await ReadAsync(id, cancellationToken)
            ?? throw new IOException("The committed Gold snapshot disappeared.");
        return new(winner, false);
    }

    private static string Key(string id) => BronzeIngestion.IsIngestionId(id)
        ? $"{GoldManifest.CurrentRulesVersion}/{id}.json" : throw new ArgumentException("Invalid snapshot ID.", nameof(id));
}
