using System.Text.Json;
using System.Text.Json.Serialization;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;

namespace FiscalDataPlatform.Infrastructure.Gold;

internal static class GoldStorageFormat
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<GoldDecision>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static async Task<GoldSnapshot> ReadAsync(Stream stream, string snapshotId, CancellationToken cancellationToken)
    {
        var result = await JsonSerializer.DeserializeAsync<GoldSnapshot>(stream, JsonOptions, cancellationToken)
            ?? throw new IOException("The Gold snapshot is missing.");
        Validate(result, snapshotId);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static void Validate(GoldSnapshot snapshot, string snapshotId)
    {
        var summary = snapshot.Summary;
        if (summary.SnapshotId != snapshotId || summary.SourceCount != snapshot.Sources.Length
            || snapshot.Quality.Sources.Selected != summary.SourceCount
            || snapshot.Lineage.Length != snapshot.Quality.SilverRows.Accepted
            || snapshot.Sources.Any(source => source is null || source.RulesVersion != summary.SilverRulesVersion
                || !IsHash(source.ResultSha256) || !IsHash(source.SourceSha256) || source.SourceFormat is not ("csv" or "json")))
        {
            throw new IOException("Invalid committed Gold snapshot.");
        }

        var ingestionIds = snapshot.Sources.Select(source => source.IngestionId).ToArray();
        GoldManifest manifest;
        try
        {
            manifest = GoldManifest.Create(summary.GoldRulesVersion, summary.SilverRulesVersion, ingestionIds);
        }
        catch (Exception exception) when (exception is ArgumentException or GoldLimitExceededException)
        {
            throw new IOException("Invalid committed Gold manifest.", exception);
        }

        if (manifest.SnapshotId != snapshotId || !manifest.IngestionIds.SequenceEqual(ingestionIds))
        {
            throw new IOException("Invalid committed Gold manifest.");
        }
    }

    private static bool IsHash(string? value) => value is not null && BronzeIngestion.IsIngestionId(value);
}
