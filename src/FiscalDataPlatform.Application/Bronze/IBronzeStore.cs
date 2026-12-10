namespace FiscalDataPlatform.Application.Bronze;

public sealed record BronzeMetadata(
    string IngestionId, string OriginalFileName, DateTimeOffset IngestedAtUtc,
    string Format, long SizeBytes, string Sha256);

public sealed record BronzeEntry(BronzeMetadata Metadata, string ImportKey);

public sealed record BronzePublication(BronzeEntry Attempt, BronzeEntry? Existing);

public sealed record BronzeContent(BronzeMetadata Metadata, Stream Stream);

public interface IBronzeStore
{
    Task<BronzePublication> PublishAsync(string ingestionId,
        Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken);

    Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken);

    // The caller owns the returned stream.
    Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken);
}
