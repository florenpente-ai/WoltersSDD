using System.Globalization;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Domain.Invoices;

namespace FiscalDataPlatform.Application.Gold;

internal static class GoldCalculation
{
    internal static GoldSnapshot Build(GoldManifest manifest, IReadOnlyList<GoldSource> sources, CancellationToken token)
    {
        var groups = new Dictionary<(string CustomerId, string InvoiceId), List<Candidate>>();
        var counts = new SilverCounts(0, 0, 0, 0);
        var rowReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var documentReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var documentsRejected = 0;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            if (source.Counts is { } rows)
            {
                counts = new(counts.Total + rows.Total, counts.Accepted + rows.Accepted,
                    counts.Duplicates + rows.Duplicates, counts.Rejected + rows.Rejected);
            }
            else
            {
                documentsRejected++;
                AddReason(documentReasons, source.DocumentReason!, 1);
            }

            foreach (var reason in source.RejectionReasons)
            {
                token.ThrowIfCancellationRequested();
                AddReason(rowReasons, reason.Code, reason.Count);
            }

            foreach (var accepted in source.Accepted.OrderBy(row => row.SourceOrdinal))
            {
                token.ThrowIfCancellationRequested();
                var identity = (accepted.Invoice.CustomerId, accepted.Invoice.InvoiceId);
                if (!groups.TryGetValue(identity, out var group))
                {
                    group = [];
                    groups.Add(identity, group);
                }

                group.Add(new(new(source.Reference.IngestionId, accepted.SourceOrdinal), accepted.Invoice));
            }
        }

        var fiscal = new FiscalViews();
        var lineage = new List<GoldLineage>(counts.Accepted);
        var included = 0;
        var duplicates = 0;
        var conflicts = 0;
        var conflictingIdentities = 0;
        foreach (var group in groups.Values)
        {
            token.ThrowIfCancellationRequested();
            // Sources arrive in canonical ingestion order and their rows were visited by ordinal.
            var first = group[0];
            if (HasConflict(group, first.Invoice, token))
            {
                conflictingIdentities++;
                conflicts += group.Count;
                foreach (var candidate in group)
                {
                    token.ThrowIfCancellationRequested();
                    lineage.Add(new(candidate.Reference, GoldDecision.Conflict, first.Reference));
                }

                continue;
            }

            included++;
            fiscal.Add(first.Invoice);
            lineage.Add(new(first.Reference, GoldDecision.Included, null));
            for (var index = 1; index < group.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                lineage.Add(new(group[index].Reference, GoldDecision.Duplicate, first.Reference));
                duplicates++;
            }
        }

        var summary = new GoldSummary(manifest.SnapshotId, manifest.GoldRulesVersion, manifest.SilverRulesVersion, sources.Count);
        var quality = new GoldQuality(new(sources.Count, sources.Count - documentsRejected, documentsRejected), counts,
            OrderedReasons(rowReasons), OrderedReasons(documentReasons), new(included, duplicates, conflicts, conflictingIdentities));
        var result = new GoldSnapshot(summary, sources.Select(source => source.Reference).ToArray(), fiscal.Build(token), quality,
            lineage.OrderBy(item => item.Source.IngestionId, StringComparer.Ordinal).ThenBy(item => item.Source.SourceOrdinal).ToArray());
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static bool HasConflict(List<Candidate> group, Invoice invoice, CancellationToken token)
    {
        foreach (var candidate in group)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Invoice != invoice)
            {
                return true;
            }
        }

        return false;
    }

    private static void AddReason(Dictionary<string, int> counts, string reason, int count) =>
        counts[reason] = counts.GetValueOrDefault(reason) + count;

    private static GoldReasonCount[] OrderedReasons(Dictionary<string, int> counts) =>
        counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new GoldReasonCount(pair.Key, pair.Value)).ToArray();

    private sealed record Candidate(GoldRecordReference Reference, Invoice Invoice);

    private sealed class FiscalViews
    {
        private readonly Dictionary<Bucket, GoldAmounts> _totals = [];
        private readonly Dictionary<Bucket, GoldAmounts> _customers = [];
        private readonly Dictionary<Bucket, GoldAmounts> _months = [];
        private readonly Dictionary<Bucket, GoldAmounts> _rates = [];
        private readonly Dictionary<Bucket, GoldAmounts> _combined = [];

        internal void Add(Invoice invoice)
        {
            var currency = invoice.Currency;
            var month = invoice.IssuedOn.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var rate = EffectiveRate(invoice.NetAmount, invoice.TaxAmount);
            Add(_totals, new(currency), invoice);
            Add(_customers, new(currency, CustomerId: invoice.CustomerId), invoice);
            Add(_months, new(currency, Month: month), invoice);
            Add(_rates, new(currency, VatRate: rate), invoice);
            Add(_combined, new(currency, invoice.CustomerId, month, rate), invoice);
        }

        internal GoldAggregates Build(CancellationToken token) =>
            new(Ordered(_totals, token), Ordered(_customers, token), Ordered(_months, token),
                Ordered(_rates, token), Ordered(_combined, token));

        private static decimal? EffectiveRate(decimal netAmount, decimal vatAmount)
        {
            if (netAmount == 0)
            {
                return null;
            }

            var netCents = netAmount * 100;
            var scaledVatCents = vatAmount * 1_000_000;
            var remainder = scaledVatCents % netCents;
            var hundredthsOfPercent = (scaledVatCents - remainder) / netCents;
            // Round the ratio once using its exact remainder.
            return (hundredthsOfPercent + (remainder * 2 >= netCents ? 1 : 0)) / 100;
        }

        private static void Add(Dictionary<Bucket, GoldAmounts> view, Bucket bucket, Invoice invoice)
        {
            var amounts = view.GetValueOrDefault(bucket) ?? new GoldAmounts(0, 0.00m, 0.00m, 0.00m);
            view[bucket] = amounts.Add(invoice);
        }

        private static GoldAggregate[] Ordered(Dictionary<Bucket, GoldAmounts> view, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return view.OrderBy(pair => pair.Key.Currency, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.CustomerId, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Month, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.VatRate)
                .Select(pair => new GoldAggregate(pair.Key.Currency, pair.Key.CustomerId, pair.Key.Month, pair.Key.VatRate, pair.Value))
                .ToArray();
        }

        private readonly record struct Bucket(string Currency, string? CustomerId = null, string? Month = null, decimal? VatRate = null);
    }
}
