using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Domain.Invoices;

namespace FiscalDataPlatform.Application.Gold;

public sealed record GoldSourceReference(
    string IngestionId, string RulesVersion, string ResultSha256, string SourceSha256, string SourceFormat);

public sealed record GoldSource(
    GoldSourceReference Reference, SilverCounts? Counts, IReadOnlyList<SilverAccepted> Accepted,
    IReadOnlyList<GoldReasonCount> RejectionReasons, string? DocumentReason);

public sealed record GoldRecordReference(string IngestionId, int SourceOrdinal);

public enum GoldDecision { Included, Duplicate, Conflict }

public sealed record GoldLineage(GoldRecordReference Source, GoldDecision Decision, GoldRecordReference? GroupReference);

public sealed record GoldAmounts(int InvoiceCount, decimal NetAmount, decimal VatAmount, decimal GrossAmount)
{
    internal GoldAmounts Add(Invoice invoice) =>
        new(InvoiceCount + 1, NetAmount + invoice.NetAmount, VatAmount + invoice.TaxAmount, GrossAmount + invoice.TotalAmount);
}

public sealed record GoldAggregate(string Currency, string? CustomerId, string? Month, decimal? VatRate, GoldAmounts Amounts);

public sealed record GoldAggregates(
    GoldAggregate[] TotalsByCurrency, GoldAggregate[] ByCustomer, GoldAggregate[] ByMonth,
    GoldAggregate[] ByVatRate, GoldAggregate[] ByCustomerMonthVatRate);

public sealed record GoldReasonCount(string Code, int Count);
public sealed record GoldSourceCounts(int Selected, int Completed, int DocumentRejected);
public sealed record GoldDecisionCounts(int Included, int Duplicates, int ConflictCandidates, int ConflictingIdentities);

public sealed record GoldQuality(
    GoldSourceCounts Sources, SilverCounts SilverRows, GoldReasonCount[] RowRejectionReasons,
    GoldReasonCount[] DocumentRejectionReasons, GoldDecisionCounts GoldDecisions);

public sealed record GoldSummary(string SnapshotId, string GoldRulesVersion, string SilverRulesVersion, int SourceCount);

public sealed record GoldSnapshot(
    GoldSummary Summary, GoldSourceReference[] Sources, GoldAggregates Aggregates, GoldQuality Quality, GoldLineage[] Lineage);

public interface IGoldSilverSource
{
    Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken);
}

public interface IGoldSnapshotStore
{
    Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken);
    Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken);
}

public readonly record struct GoldPublication(GoldSnapshot Snapshot, bool Created);

public enum GoldOutcome { Published, Replayed, SourceNotFound, LimitExceeded }

public sealed record GoldProcessing(GoldOutcome Outcome, GoldSummary? Summary = null);
