using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Silver;

namespace FiscalDataPlatform.Infrastructure.Blob;

public sealed class BlobSilverStore(AzuriteStorage storage) : ISilverResultStore, IGoldSilverSource
{
    public async Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken cancellationToken)
    {
        var blob = await storage.Silver.GetBlobAsync(Key(ingestionId, SilverResult.CurrentRulesVersion), cancellationToken);
        var download = await PrivateBlobContainer.DownloadAsync(blob, cancellationToken);
        if (download is null)
        {
            return null;
        }

        await using var content = download.Content;
        return await SilverStorageFormat.ReadAsync(content, ingestionId, cancellationToken);
    }

    public async Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken)
    {
        if (!GoldManifest.IsSupportedSilverVersion(rulesVersion))
        {
            throw new ArgumentException("Unsupported Silver result version.", nameof(rulesVersion));
        }

        var blob = await storage.Silver.GetBlobAsync(Key(ingestionId, rulesVersion), cancellationToken);
        var download = await PrivateBlobContainer.DownloadAsync(blob, cancellationToken);
        if (download is null)
        {
            return null;
        }

        await using var content = download.Content;
        return await SilverStorageFormat.ReadForGoldAsync(content, download.Details.ContentLength,
            ingestionId, rulesVersion, cancellationToken);
    }

    public async Task<SilverPublication> PublishAsync(SilverResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SilverStorageFormat.Validate(result, result.IngestionId, SilverResult.CurrentRulesVersion);

        var key = Key(result.IngestionId, SilverResult.CurrentRulesVersion);
        await using var staging = new BlobStaging();
        await JsonSerializer.SerializeAsync(staging.Content, result, SilverStorageFormat.JsonOptions, cancellationToken);
        
        var blob = await storage.Silver.GetBlobAsync(key, cancellationToken);
        
        if (await PrivateBlobContainer.TryPublishAsync(blob, staging.Content, "application/json", null, cancellationToken))
        {
            return new(result, true);
        }

        var winner = await ReadAsync(result.IngestionId, cancellationToken)
            ?? throw new IOException("The committed Silver result disappeared.");
        return new(winner, false);
    }

    private static string Key(string id, string version) => BronzeIngestion.IsIngestionId(id)
        ? $"{id}/{version}.json" : throw new ArgumentException("Invalid ingestion ID.", nameof(id));
}
