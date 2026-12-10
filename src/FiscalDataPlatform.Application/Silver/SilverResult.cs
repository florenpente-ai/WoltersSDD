using System.Text.Json.Serialization;
using FiscalDataPlatform.Domain.Invoices;

namespace FiscalDataPlatform.Application.Silver;

public sealed record SilverCounts(int Total, int Accepted, int Duplicates, int Rejected);
public sealed record SilverAccepted(int SourceOrdinal, Invoice Invoice);
public sealed record SilverDuplicate(int SourceOrdinal, int AcceptedSourceOrdinal);
public sealed record SilverEvidence(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CsvFields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JsonElement = null);
public sealed record SilverRejected(int SourceOrdinal, SilverEvidence Evidence, IReadOnlyList<InvoiceRejection> Reasons);

public sealed record SilverResult(
    string IngestionId, string RulesVersion, string SourceSha256, string SourceFormat, string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SilverCounts? Counts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SilverAccepted>? Accepted = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SilverDuplicate>? Duplicates = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SilverRejected>? Rejected = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CsvHeader = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DocumentReason = null)
{
    public const string CurrentRulesVersion = "v1";
    public const string Completed = "completed";
    public const string DocumentRejected = "document_rejected";
}

public readonly record struct SilverPublication(SilverResult Result, bool Created);

public interface ISilverResultStore
{
    Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken cancellationToken);
    Task<SilverPublication> PublishAsync(SilverResult result, CancellationToken cancellationToken);
}
