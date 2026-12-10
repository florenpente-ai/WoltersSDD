using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;

namespace FiscalDataPlatform.Infrastructure.Bronze;

internal static class BronzeStorageFormat
{
    internal static readonly JsonSerializerOptions MetadataOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static BronzeEntry Validate(BronzeEntry? entry, string ingestionId)
    {
        if (entry?.Metadata is not { } metadata || metadata.IngestionId != ingestionId
            || metadata.OriginalFileName is null || !BronzeIngestion.IsSafeFileName(metadata.OriginalFileName)
            || metadata.Format is not ("csv" or "json") || metadata.IngestedAtUtc == default
            || !metadata.OriginalFileName.EndsWith("." + metadata.Format, StringComparison.OrdinalIgnoreCase)
            || metadata.IngestedAtUtc.Offset != TimeSpan.Zero
            || metadata.Sha256 is null || !BronzeIngestion.IsIngestionId(metadata.Sha256)
            || entry.ImportKey is null || !BronzeIngestion.IsImportKey(entry.ImportKey))
        {
            throw new IOException("The committed Bronze metadata is invalid.");
        }

        return entry;
    }

    internal static void VerifySize(BronzeEntry entry, long size)
    {
        if (size != entry.Metadata.SizeBytes)
        {
            throw new IOException("The committed Bronze payload size is inconsistent.");
        }
    }
}
