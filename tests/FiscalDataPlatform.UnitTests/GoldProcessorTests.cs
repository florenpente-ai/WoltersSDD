using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Domain.Invoices;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class GoldProcessorTests
{
    private static readonly string First = new('a', 64);
    private static readonly string Second = new('b', 64);
    private static readonly string Third = new('c', 64);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Same_invoice_counts_once_with_stable_lineage_and_ordinal_identity()
    {
        var invoice = Invoice("invoice", 0.10m, 0.20m);
        var source = new TestStore(
            Source(First, invoice),
            Source(Second, invoice, invoice with { CustomerId = "other" }, invoice with { InvoiceId = "Invoice" }));

        var snapshot = await CalculateAsync(source, Second, First);
        Assert.Equal(new GoldDecisionCounts(3, 1, 0, 0), snapshot.Quality.GoldDecisions);
        var duplicate = Assert.Single(snapshot.Lineage, row => row.Decision == GoldDecision.Duplicate);
        Assert.Equal(new GoldRecordReference(Second, 1), duplicate.Source);
        Assert.Equal(new GoldRecordReference(First, 1), duplicate.GroupReference);
        Assert.Equal(new GoldAmounts(3, 0.30m, 0.60m, 0.90m), Assert.Single(snapshot.Aggregates.TotalsByCurrency).Amounts);

        var reverse = await CalculateAsync(new TestStore(source.Sources), First, Second);
        Assert.Equal(snapshot.Summary, reverse.Summary);
        Assert.Equal(snapshot.Lineage, reverse.Lineage);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("currency")]
    [InlineData("net")]
    [InlineData("vat")]
    [InlineData("gross")]
    public async Task Conflicts_exclude_all_candidates_even_when_one_variant_repeats(string differingField)
    {
        var invoice = Invoice("conflict", 10, 2);
        var conflict = differingField switch
        {
            "date" => invoice with { IssuedOn = new(2027, 1, 1) },
            "currency" => invoice with { Currency = "USD" },
            "net" => invoice with { NetAmount = 11, TotalAmount = 13 },
            "vat" => invoice with { TaxAmount = 3, TotalAmount = 13 },
            _ => invoice with { TotalAmount = 13 }
        };
        var store = new TestStore(Source(First, invoice), Source(Second, conflict),
            Source(Third, invoice, Invoice("other", 100, 21)));
        var snapshot = await CalculateAsync(store, Third, First, Second);
        Assert.Equal(new GoldDecisionCounts(1, 0, 3, 1), snapshot.Quality.GoldDecisions);
        Assert.All(snapshot.Lineage.Where(row => row.Decision == GoldDecision.Conflict),
            row => Assert.Equal(new GoldRecordReference(First, 1), row.GroupReference));
        Assert.Equal(new GoldAmounts(1, 100, 21, 121), Assert.Single(snapshot.Aggregates.TotalsByCurrency).Amounts);
    }

    [Fact]
    public async Task Rate_rounding_groups_both_views_and_preserves_exact_amounts_and_currency()
    {
        var rows = new[]
        {
            Invoice("one", 500, 105.02m), Invoice("two", 500, 105), Invoice("three", 500, 105.03m),
            Invoice("midpoint", 200, 42.01m), Invoice("zero-rate", 0.01m, 0),
            Invoice("zero-base", 0, 0), Invoice("vat-only", 0, 1.23m),
            Invoice("new-period", 0.10m, 0.20m) with { IssuedOn = new(2027, 1, 1) },
            Invoice("other-currency", 500, 105) with { Currency = "USD" }
        };
        var snapshot = await CalculateAsync(new TestStore(Source(First, rows)), First);
        var views = snapshot.Aggregates;
        var rates = views.ByVatRate.Where(row => row.Currency == "EUR").ToArray();
        Assert.Equal(new decimal?[] { null, 0, 21.00m, 21.01m, 200 }, rates.Select(row => row.VatRate));
        Assert.Equal(new[] { 2, 1, 2, 2, 1 }, rates.Select(row => row.Amounts.InvoiceCount));
        Assert.Equal(new GoldAmounts(2, 0, 1.23m, 1.23m), rates[0].Amounts);
        Assert.Equal(new GoldAmounts(2, 700, 147.04m, 847.04m), rates[3].Amounts);
        Assert.Equal(new[] { "2026-12", "2027-01" }, views.ByMonth.Where(row => row.Currency == "EUR").Select(row => row.Month));
        Assert.Equal(2, Assert.Single(views.ByCustomerMonthVatRate,
            row => row.Currency == "EUR" && row.Month == "2026-12" && row.VatRate == 21m).Amounts.InvoiceCount);
        foreach (var total in views.TotalsByCurrency)
        {
            foreach (var view in new[] { views.ByCustomer, views.ByMonth, views.ByVatRate, views.ByCustomerMonthVatRate })
            {
                var amounts = view.Where(row => row.Currency == total.Currency).Select(row => row.Amounts).ToArray();
                Assert.Equal(total.Amounts, new(amounts.Sum(row => row.InvoiceCount), amounts.Sum(row => row.NetAmount),
                    amounts.Sum(row => row.VatAmount), amounts.Sum(row => row.GrossAmount)));
            }
        }
    }

    [Fact]
    public async Task Silver_rejection_counts_remain_separate_from_Gold_financial_and_quality_outcomes()
    {
        var rejected = Source(First) with
        {
            Counts = new(2, 0, 0, 2),
            RejectionReasons = [new("invoice_identity_conflict", 2), new("invalid_amount", 1)]
        };
        var document = Source(Second) with { Counts = null, DocumentReason = "invalid_json_syntax" };
        var valid = Source(Third, Invoice("valid", 10, 0)) with { Counts = new(2, 1, 1, 0) };
        var snapshot = await CalculateAsync(new TestStore(rejected, document, valid), First, Second, Third);
        Assert.Equal(new GoldSourceCounts(3, 2, 1), snapshot.Quality.Sources);
        Assert.Equal(new(4, 1, 1, 2), snapshot.Quality.SilverRows);
        Assert.Equal(new GoldDecisionCounts(1, 0, 0, 0), snapshot.Quality.GoldDecisions);
        Assert.Equal(new[] { new GoldReasonCount("invalid_amount", 1), new GoldReasonCount("invoice_identity_conflict", 2) },
            snapshot.Quality.RowRejectionReasons);
        Assert.Equal(new("invalid_json_syntax", 1), Assert.Single(snapshot.Quality.DocumentRejectionReasons));

        var empty = await CalculateAsync(new TestStore(rejected, document), First, Second);
        Assert.Empty(empty.Aggregates.TotalsByCurrency);
        Assert.Empty(empty.Aggregates.ByCustomerMonthVatRate);
        Assert.Equal(2, empty.Quality.SilverRows.Rejected);
    }

    [Fact]
    public async Task Excessive_total_rows_prevent_publication()
    {
        var sources = Enumerable.Range(0, 11)
            .Select(index => Source(index.ToString("x64")) with { Counts = new(10_000, 0, 0, 10_000) })
            .ToArray();
        var store = new TestStore(sources);
        using var processor = new GoldProcessor(store, store);
        var manifest = GoldManifest.Create("v1", "v1", sources.Select(source => source.Reference.IngestionId).ToArray());
        Assert.Equal(GoldOutcome.LimitExceeded, (await processor.ProcessAsync(manifest, Token)).Outcome);
        Assert.Null(store.Snapshot);
    }

    private static Invoice Invoice(string id, decimal net, decimal vat) =>
        new(id, new(2026, 12, 31), "customer", "EUR", net, vat, net + vat);

    private static GoldSource Source(string id, params Invoice[] rows) =>
        new(new(id, "v1", id, id, "json"), new(rows.Length, rows.Length, 0, 0),
            rows.Select((invoice, index) => new Application.Silver.SilverAccepted(index + 1, invoice)).ToArray(), [], null);

    private static async Task<GoldSnapshot> CalculateAsync(TestStore store, params string[] ids)
    {
        using var processor = new GoldProcessor(store, store);
        var manifest = GoldManifest.Create("v1", "v1", ids);
        Assert.Equal(GoldOutcome.Published, (await processor.ProcessAsync(manifest, Token)).Outcome);
        return Assert.IsType<GoldSnapshot>(await processor.ReadAsync(manifest.SnapshotId, Token));
    }

    private sealed class TestStore(params GoldSource[] sources) : IGoldSilverSource, IGoldSnapshotStore
    {
        public GoldSource[] Sources => sources;
        public GoldSnapshot? Snapshot { get; private set; }

        public Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken) =>
            Task.FromResult(sources.SingleOrDefault(source => source.Reference.IngestionId == ingestionId));

        public Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken) => Task.FromResult(Snapshot);

        public Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken)
        {
            Snapshot = snapshot;
            return Task.FromResult(new GoldPublication(snapshot, true));
        }
    }
}
