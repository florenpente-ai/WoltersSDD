using System.Security.Cryptography;
using System.Text;

namespace FiscalDataPlatform.Application.Bronze;

public enum BronzeOutcome
{
    Created, Replayed, Conflict, InvalidInput, UnsupportedFormat, TooLarge
}

public sealed record BronzeUpload(BronzeOutcome Outcome, BronzeMetadata? Metadata = null);

public sealed class BronzeIngestion(IBronzeStore store, TimeProvider clock, long maxUploadBytes)
{
    public long MaxUploadBytes { get; } = maxUploadBytes > 0
        ? maxUploadBytes
        : throw new ArgumentOutOfRangeException(nameof(maxUploadBytes));

    public async Task<BronzeUpload> UploadAsync(string fileName, string importKey, Stream content,
        long? contentLength, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSafeFileName(fileName) || !IsImportKey(importKey))
        {
            return new(BronzeOutcome.InvalidInput);
        }

        var format = GetFormat(fileName);
        if (format is null)
        {
            return new(BronzeOutcome.UnsupportedFormat);
        }

        if (contentLength > MaxUploadBytes)
        {
            return new(BronzeOutcome.TooLarge);
        }

        var key = importKey.ToLowerInvariant();
        var ingestionId = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("fiscal-bronze-v1:" + key)));
        try
        {
            var publication = await store.PublishAsync(ingestionId, async (destination, token) =>
            {
                var (size, checksum) = await CopyAsync(content, destination, MaxUploadBytes, token);
                return new BronzeEntry(new BronzeMetadata(ingestionId, fileName, clock.GetUtcNow(),
                    format, size, checksum), key);
            }, cancellationToken);

            var attempt = publication.Attempt.Metadata;
            if (publication.Existing is not { } existing)
            {
                return new(BronzeOutcome.Created, attempt);
            }

            var original = existing.Metadata;
            return existing.ImportKey == key && original.OriginalFileName == fileName
                && original.Format == format && original.SizeBytes == attempt.SizeBytes
                && original.Sha256 == attempt.Sha256
                ? new(BronzeOutcome.Replayed, original)
                : new(BronzeOutcome.Conflict);
        }
        catch (UploadTooLargeException)
        {
            return new(BronzeOutcome.TooLarge);
        }
    }

    public Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken) =>
        store.ReadMetadataAsync(RequireIngestionId(ingestionId), cancellationToken);

    public Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken) =>
        store.OpenContentAsync(RequireIngestionId(ingestionId), cancellationToken);

    public static bool IsIngestionId(string value) =>
        value.Length == 64 && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsImportKey(string value) =>
        value.Length == 36 && Guid.TryParseExact(value, "D", out _)
        && value[14] == '4' && char.ToLowerInvariant(value[19]) is '8' or '9' or 'a' or 'b';

    public static bool IsSafeFileName(string value) =>
        value.Length > 0 && value != "." && value != ".."
        && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1])
        && Encoding.UTF8.GetByteCount(value) <= 255
        && value.All(character => !char.IsControl(character) && character is not ('/' or '\\' or ':'));

    private static string? GetFormat(string fileName)
    {
        var extension = fileName.LastIndexOf('.');
        if (extension <= 0)
        {
            return null;
        }

        return fileName.AsSpan(extension) switch
        {
            var suffix when suffix.Equals(".csv", StringComparison.OrdinalIgnoreCase) => "csv",
            var suffix when suffix.Equals(".json", StringComparison.OrdinalIgnoreCase) => "json",
            _ => null
        };
    }

    private static string RequireIngestionId(string value) =>
        IsIngestionId(value) ? value : throw new ArgumentException("Invalid ingestion ID.", nameof(value));

    private static async Task<(long Size, string Checksum)> CopyAsync(Stream source, Stream destination,
        long limit, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long size = 0;
        while (true)
        {
            var remaining = limit - size;
            var readLength = remaining >= buffer.Length ? buffer.Length : (int)remaining + 1;
            var count = await source.ReadAsync(buffer.AsMemory(0, readLength), cancellationToken);
            if (count == 0)
            {
                return (size, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }

            if (count > remaining)
            {
                throw new UploadTooLargeException();
            }

            hash.AppendData(buffer.AsSpan(0, count));
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            size += count;
        }
    }

    private sealed class UploadTooLargeException : Exception;
}
