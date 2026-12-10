using System.Text.Json;
using Azure;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Infrastructure.Bronze;

namespace FiscalDataPlatform.Infrastructure.Blob;

public sealed class BlobBronzeStore(AzuriteStorage storage) : IBronzeStore
{
    private const string EntryMetadata = "bronze_entry_v1";

    public async Task<BronzePublication> PublishAsync(string ingestionId,
        Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken)
    {
        var key = Key(ingestionId);
        cancellationToken.ThrowIfCancellationRequested();
        await using var stage = new BlobStaging();
        var attempt = await write(stage.Content, cancellationToken);
        await stage.Content.FlushAsync(cancellationToken);
        var metadata = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(attempt, BronzeStorageFormat.MetadataOptions));
        if (metadata.Length + EntryMetadata.Length > 8 * 1024)
        {
            throw new IOException("The Bronze entry exceeds the Blob metadata limit.");
        }

        var blob = await storage.Bronze.GetBlobAsync(key, cancellationToken);
        if (await PrivateBlobContainer.TryPublishAsync(blob, stage.Content, "application/octet-stream",
            new Dictionary<string, string> { [EntryMetadata] = metadata }, cancellationToken))
        {
            return new(attempt, null);
        }

        var existing = await ReadEntryAsync(ingestionId, cancellationToken)
            ?? throw new IOException("The committed Bronze entry disappeared.");
        return new(attempt, existing);
    }

    public async Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
        (await ReadEntryAsync(ingestionId, cancellationToken))?.Metadata;

    public async Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken)
    {
        var blob = await storage.Bronze.GetBlobAsync(Key(ingestionId), cancellationToken);
        var download = await PrivateBlobContainer.DownloadAsync(blob, cancellationToken);
        if (download is null)
        {
            return null;
        }

        try
        {
            var entry = Decode(download.Details.Metadata, ingestionId, download.Details.ContentLength);
            return new(entry.Metadata, download.Content);
        }
        catch
        {
            await download.Content.DisposeAsync();
            throw;
        }
    }

    private async Task<BronzeEntry?> ReadEntryAsync(string ingestionId, CancellationToken token)
    {
        var blob = await storage.Bronze.GetBlobAsync(Key(ingestionId), token);
        try
        {
            var properties = (await blob.GetPropertiesAsync(cancellationToken: token)).Value;
            return Decode(properties.Metadata, ingestionId, properties.ContentLength);
        }
        catch (RequestFailedException exception) when (PrivateBlobContainer.IsMissing(exception))
        {
            return null;
        }
    }

    private static BronzeEntry Decode(IDictionary<string, string> metadata, string ingestionId, long length)
    {
        if (!metadata.TryGetValue(EntryMetadata, out var value) || value.Length + EntryMetadata.Length > 8 * 1024)
        {
            throw new IOException("The committed Bronze metadata is missing or invalid.");
        }

        var entry = BronzeStorageFormat.Validate(
            JsonSerializer.Deserialize<BronzeEntry>(Convert.FromBase64String(value), BronzeStorageFormat.MetadataOptions), ingestionId);
        BronzeStorageFormat.VerifySize(entry, length);
        return entry;
    }

    private static string Key(string id) => BronzeIngestion.IsIngestionId(id)
        ? $"{id}/content.bin" : throw new ArgumentException("Invalid ingestion ID.", nameof(id));
}
