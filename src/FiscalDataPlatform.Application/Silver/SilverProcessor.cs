using System.Security.Cryptography;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Domain.Invoices;

namespace FiscalDataPlatform.Application.Silver;

public enum SilverOutcome { Published, Replayed, SourceNotFound, IntegrityMismatch, TooLarge }

public sealed record SilverProcessing(SilverOutcome Outcome, SilverResult? Result = null);

public sealed class SilverProcessor : IDisposable
{
    public const int DefaultMaxInputBytes = 10 * 1024 * 1024;
    public const int DefaultMaxRecords = 10_000;

    private readonly BronzeIngestion _bronze;
    private readonly ISilverResultStore _results;
    private readonly int _maxInputBytes;
    private readonly int _maxRecords;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SilverProcessor(BronzeIngestion bronze, ISilverResultStore results,
        int maxInputBytes = DefaultMaxInputBytes, int maxRecords = DefaultMaxRecords)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInputBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxInputBytes, DefaultMaxInputBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRecords, DefaultMaxRecords);
        _bronze = bronze;
        _results = results;
        _maxInputBytes = maxInputBytes;
        _maxRecords = maxRecords;
    }

    public Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken token) =>
        _results.ReadAsync(RequireIngestionId(ingestionId), token);

    public async Task<SilverProcessing> ProcessAsync(string ingestionId, CancellationToken token)
    {
        RequireIngestionId(ingestionId);
        await _gate.WaitAsync(token);
        try
        {
            var source = await _bronze.OpenContentAsync(ingestionId, token);
            if (source is null)
            {
                return new(SilverOutcome.SourceNotFound);
            }

            var metadata = source.Metadata;
            using var snapshot = new MemoryStream();
            await using (var stream = source.Stream)
            {
                if (metadata.SizeBytes > _maxInputBytes)
                {
                    return new(SilverOutcome.TooLarge);
                }

                var sha256 = await CopyAndHashAsync(stream, snapshot, token);
                if (snapshot.Length != metadata.SizeBytes || sha256 != metadata.Sha256)
                {
                    return new(SilverOutcome.IntegrityMismatch);
                }
            }

            var existing = await _results.ReadAsync(ingestionId, token);
            if (existing is not null)
            {
                return CheckResult(existing, metadata, created: false);
            }

            var document = SilverInputReader.Read(snapshot.GetBuffer().AsSpan(0, (int)snapshot.Length),
                metadata.Format, _maxRecords, token);
            var result = Classify(metadata, document, token);
            token.ThrowIfCancellationRequested();
            var published = await _results.PublishAsync(result, token);
            return CheckResult(published.Result, metadata, published.Created);
        }
        catch (SilverLimitExceededException)
        {
            return new(SilverOutcome.TooLarge);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private SilverProcessing CheckResult(SilverResult result, BronzeMetadata source, bool created)
    {
        if (result.IngestionId != source.IngestionId || result.RulesVersion != SilverResult.CurrentRulesVersion
            || result.SourceSha256 != source.Sha256 || result.SourceFormat != source.Format)
        {
            return new(SilverOutcome.IntegrityMismatch);
        }

        return result.Counts?.Total > _maxRecords
            ? new(SilverOutcome.TooLarge)
            : new(created ? SilverOutcome.Published : SilverOutcome.Replayed, result);
    }

    private static SilverResult Classify(BronzeMetadata source, SilverDocument document, CancellationToken token)
    {
        if (document.Reason is { } reason)
        {
            return new(source.IngestionId, SilverResult.CurrentRulesVersion, source.Sha256, source.Format,
                SilverResult.DocumentRejected, DocumentReason: reason);
        }

        var candidates = new List<(SourceRecord Source, Invoice Invoice)>();
        var accepted = new List<SilverAccepted>();
        var duplicates = new List<SilverDuplicate>();
        var rejected = new List<SilverRejected>();
        foreach (var record in document.Records)
        {
            token.ThrowIfCancellationRequested();
            if (record.Input is null)
            {
                rejected.Add(new(record.Ordinal, record.Evidence, [new("invalid_record_shape")]));
                continue;
            }

            var (invoice, reasons) = InvoiceValidation.Validate(record.Input);
            if (invoice is null)
            {
                rejected.Add(new(record.Ordinal, record.Evidence, reasons));
            }
            else
            {
                candidates.Add((record, invoice));
            }
        }

        foreach (var group in candidates.GroupBy(item => (item.Invoice.CustomerId, item.Invoice.InvoiceId)))
        {
            token.ThrowIfCancellationRequested();
            var first = group.First();
            if (group.Any(item => item.Invoice != first.Invoice))
            {
                rejected.AddRange(group.Select(item => new SilverRejected(item.Source.Ordinal,
                    item.Source.Evidence, [new("invoice_identity_conflict")])));
                continue;
            }

            accepted.Add(new(first.Source.Ordinal, first.Invoice));
            duplicates.AddRange(group.Skip(1).Select(item => new SilverDuplicate(item.Source.Ordinal, first.Source.Ordinal)));
        }

        var counts = new SilverCounts(document.Records.Count, accepted.Count, duplicates.Count, rejected.Count);
        return new(source.IngestionId, SilverResult.CurrentRulesVersion, source.Sha256, source.Format,
            SilverResult.Completed, counts, accepted.OrderBy(item => item.SourceOrdinal).ToArray(),
            duplicates.OrderBy(item => item.SourceOrdinal).ToArray(),
            rejected.OrderBy(item => item.SourceOrdinal).ToArray(), document.CsvHeader);
    }

    private async Task<string> CopyAndHashAsync(Stream source, MemoryStream snapshot, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var remaining = _maxInputBytes - (int)snapshot.Length;
            var count = await source.ReadAsync(buffer.AsMemory(0, Math.Min(remaining + 1, buffer.Length)), token);
            if (count == 0)
            {
                token.ThrowIfCancellationRequested();
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }

            if (count > remaining)
            {
                throw new SilverLimitExceededException();
            }

            hash.AppendData(buffer.AsSpan(0, count));
            snapshot.Write(buffer.AsSpan(0, count));
        }
    }

    private static string RequireIngestionId(string value) =>
        BronzeIngestion.IsIngestionId(value) ? value : throw new ArgumentException("Invalid ingestion ID.", nameof(value));
}
