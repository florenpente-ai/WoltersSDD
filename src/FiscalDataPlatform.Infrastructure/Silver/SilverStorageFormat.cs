using System.Security.Cryptography;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;

namespace FiscalDataPlatform.Infrastructure.Silver;

internal static class SilverStorageFormat
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private static readonly JsonSerializerOptions GoldReadJsonOptions = new(JsonOptions)
    {
        AllowDuplicateProperties = false
    };

    internal static async Task<SilverResult> ReadAsync(Stream stream, string ingestionId, CancellationToken cancellationToken)
    {
        var result = await JsonSerializer.DeserializeAsync<SilverResult>(stream, JsonOptions, cancellationToken)
            ?? throw new IOException("The Silver result is missing.");
        Validate(result, ingestionId, SilverResult.CurrentRulesVersion);
        return result;
    }

    internal static async Task<GoldSource> ReadForGoldAsync(Stream stream, long size, string ingestionId,
        string rulesVersion, CancellationToken cancellationToken)
    {
        if (size > GoldManifest.MaxSilverResultBytes)
        {
            throw new GoldLimitExceededException();
        }

        var bytes = GC.AllocateUninitializedArray<byte>((int)size);
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0)
        {
            throw new IOException("The committed Silver result changed during the read.");
        }

        using var buffer = new MemoryStream(bytes, writable: false);
        var result = await JsonSerializer.DeserializeAsync<SilverResult>(buffer, GoldReadJsonOptions, cancellationToken)
            ?? throw new IOException("The Silver result is missing.");
        Validate(result, ingestionId, rulesVersion);
        cancellationToken.ThrowIfCancellationRequested();
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var reference = new GoldSourceReference(ingestionId, rulesVersion, fingerprint, result.SourceSha256, result.SourceFormat);
        return SilverGoldProjection.Create(result, reference, cancellationToken);
    }

    internal static void Validate(SilverResult result, string ingestionId, string rulesVersion)
    {
        if (result.IngestionId != ingestionId || result.RulesVersion != rulesVersion
            || result.SourceSha256 is null || !BronzeIngestion.IsIngestionId(result.SourceSha256)
            || result.SourceFormat is not ("csv" or "json"))
        {
            throw new IOException("Invalid Silver result identity.");
        }

        var complete = result is { Status: SilverResult.Completed, Counts: { } counts, DocumentReason: null }
            && counts.Accepted == result.Accepted?.Count && counts.Duplicates == result.Duplicates?.Count
            && counts.Rejected == result.Rejected?.Count && counts.Total == counts.Accepted + counts.Duplicates + counts.Rejected;
        var rejected = result is { Status: SilverResult.DocumentRejected, DocumentReason.Length: > 0,
            Counts: null, Accepted: null, Duplicates: null, Rejected: null, CsvHeader: null };
        if (!complete && !rejected)
        {
            throw new IOException("Incomplete Silver result.");
        }
    }
}
