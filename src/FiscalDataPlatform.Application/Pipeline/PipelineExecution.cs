using System.Text.Json.Serialization;
using FiscalDataPlatform.Application.Gold;

namespace FiscalDataPlatform.Application.Pipeline;

public static class PipelineActivityTypes
{
    public const string Silver = "silver";
    public const string Gold = "gold";
}

public static class PipelineActivityStatuses
{
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Blocked = "blocked";
}

public static class PipelinePublicationDispositions
{
    public const string Published = "published";
    public const string Replayed = "replayed";
}

public static class PipelineFailureCodes
{
    public const string BronzeIngestionNotFound = "bronze_ingestion_not_found";
    public const string BronzeIntegrityMismatch = "bronze_integrity_mismatch";
    public const string SilverLimitExceeded = "silver_limit_exceeded";
    public const string SilverResultNotFound = "silver_result_not_found";
    public const string GoldLimitExceeded = "gold_limit_exceeded";
}

public sealed record SilverPipelineReference(string IngestionId, string RulesVersion);

public sealed record PipelineActivity(
    string Name,
    string Type,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IngestionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SilverPipelineReference? SilverResultReference = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SilverBusinessStatus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FailureCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicationDisposition = null);

public sealed record PipelineExecution(
    string CorrelationId,
    string Status,
    IReadOnlyList<PipelineActivity> Activities,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoldSummary? GoldReference = null);

public sealed class PipelineActivityException : Exception
{
    public PipelineActivityException(string activityType, Exception innerException)
        : base("A pipeline activity failed unexpectedly.", innerException)
    {
        if (activityType is not PipelineActivityTypes.Silver and not PipelineActivityTypes.Gold)
        {
            throw new ArgumentOutOfRangeException(nameof(activityType));
        }

        ActivityType = activityType;
    }

    public string ActivityType { get; }
}
