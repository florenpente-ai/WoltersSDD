using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Domain.Invoices;

namespace FiscalDataPlatform.Infrastructure.Silver;

internal static class SilverGoldProjection
{
    internal static GoldSource Create(SilverResult result, GoldSourceReference reference, CancellationToken cancellationToken)
    {
        if (result.Counts is not { } counts)
        {
            if (!SilverV1InputContract.IsValidDocumentRejection(result.SourceFormat, result.DocumentReason))
            {
                throw InvalidResult();
            }

            return new(reference, null, [], [], result.DocumentReason);
        }

        var isCsv = result.SourceFormat == "csv";
        if (counts.Total < 0 || counts.Total > SilverProcessor.DefaultMaxRecords
            || (isCsv ? !SilverV1InputContract.IsValidCsvHeader(result.CsvHeader) : result.CsvHeader is not null))
        {
            throw InvalidResult();
        }

        var ordinals = new bool[counts.Total];
        var acceptedOrdinals = new HashSet<int>();
        var identities = new HashSet<(string CustomerId, string InvoiceId)>();
        foreach (var accepted in result.Accepted!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (accepted?.Invoice is not { } invoice || !InvoiceValidation.IsNormalized(invoice)
                || !identities.Add((invoice.CustomerId, invoice.InvoiceId)))
            {
                throw InvalidResult();
            }

            MarkOrdinal(ordinals, accepted.SourceOrdinal);
            acceptedOrdinals.Add(accepted.SourceOrdinal);
        }

        foreach (var duplicate in result.Duplicates!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (duplicate is null || duplicate.AcceptedSourceOrdinal >= duplicate.SourceOrdinal
                || !acceptedOrdinals.Contains(duplicate.AcceptedSourceOrdinal))
            {
                throw InvalidResult();
            }

            MarkOrdinal(ordinals, duplicate.SourceOrdinal);
        }

        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rejected in result.Rejected!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rejected?.Reasons is not { Count: > 0 } || !HasEvidence(rejected.Evidence, isCsv))
            {
                throw InvalidResult();
            }

            MarkOrdinal(ordinals, rejected.SourceOrdinal);
            var rowReasons = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reason in rejected.Reasons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reason?.Code is not ("required_field" or "invalid_identifier" or "invalid_date" or "invalid_currency"
                    or "invalid_amount" or "total_mismatch" or "invalid_record_shape" or "invoice_identity_conflict"))
                {
                    throw InvalidResult();
                }

                if (rowReasons.Add(reason.Code))
                {
                    reasons[reason.Code] = reasons.GetValueOrDefault(reason.Code) + 1;
                }
            }
        }

        return new(reference, counts, result.Accepted, reasons.Select(pair => new GoldReasonCount(pair.Key, pair.Value)).ToArray(), null);
    }

    private static void MarkOrdinal(bool[] ordinals, int ordinal)
    {
        if (ordinal <= 0 || ordinal > ordinals.Length || ordinals[ordinal - 1])
        {
            throw InvalidResult();
        }

        ordinals[ordinal - 1] = true;
    }

    private static IOException InvalidResult() => new("Inconsistent committed Silver result.");

    private static bool HasEvidence(SilverEvidence? evidence, bool isCsv) => isCsv
        ? evidence is { CsvFields: { Length: > 0 }, JsonElement: null }
        : evidence is { CsvFields: null, JsonElement.Length: > 0 };
}
