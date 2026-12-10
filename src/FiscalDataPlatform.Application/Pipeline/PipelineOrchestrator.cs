using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;

namespace FiscalDataPlatform.Application.Pipeline;

public sealed class PipelineOrchestrator(SilverProcessor silver, GoldProcessor gold)
{
    public async Task<PipelineExecution> ExecuteAsync(
        PipelineRequest request, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);

        var activities = new List<PipelineActivity>(request.IngestionIds.Count + 1);
        var silverFailed = false;
        foreach (var ingestionId in request.IngestionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var activity = await ExecuteSilverAsync(ingestionId, cancellationToken);
            activities.Add(activity);
            silverFailed |= activity.Status == PipelineActivityStatuses.Failed;
        }

        if (silverFailed)
        {
            activities.Add(new("gold", PipelineActivityTypes.Gold, PipelineActivityStatuses.Blocked));
            return new(correlationId, "failed", activities);
        }

        var goldActivity = await ExecuteGoldAsync(request.GoldManifest, cancellationToken);
        activities.Add(goldActivity.Activity);
        return goldActivity.Summary is { } summary
            ? new(correlationId, "completed", activities, summary)
            : new(correlationId, "failed", activities);
    }

    private async Task<PipelineActivity> ExecuteSilverAsync(string ingestionId, CancellationToken cancellationToken)
    {
        SilverProcessing result;
        try
        {
            result = await silver.ProcessAsync(ingestionId, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PipelineActivityException(PipelineActivityTypes.Silver, exception);
        }

        return result.Outcome switch
        {
            SilverOutcome.Published or SilverOutcome.Replayed when result.Result is { } silverResult =>
                CompletedSilver(ingestionId, silverResult, result.Outcome == SilverOutcome.Published
                    ? PipelinePublicationDispositions.Published : PipelinePublicationDispositions.Replayed),
            SilverOutcome.SourceNotFound => FailedSilver(ingestionId, PipelineFailureCodes.BronzeIngestionNotFound),
            SilverOutcome.IntegrityMismatch => FailedSilver(ingestionId, PipelineFailureCodes.BronzeIntegrityMismatch),
            SilverOutcome.TooLarge => FailedSilver(ingestionId, PipelineFailureCodes.SilverLimitExceeded),
            _ => throw new PipelineActivityException(PipelineActivityTypes.Silver,
                new InvalidOperationException("Silver returned an invalid processing result."))
        };
    }

    private async Task<(PipelineActivity Activity, GoldSummary? Summary)> ExecuteGoldAsync(
        GoldManifest manifest, CancellationToken cancellationToken)
    {
        GoldProcessing result;
        try
        {
            result = await gold.ProcessAsync(manifest, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PipelineActivityException(PipelineActivityTypes.Gold, exception);
        }

        return result.Outcome switch
        {
            GoldOutcome.Published or GoldOutcome.Replayed when result.Summary is { } summary =>
                (new("gold", PipelineActivityTypes.Gold, PipelineActivityStatuses.Completed,
                    PublicationDisposition: result.Outcome == GoldOutcome.Published
                        ? PipelinePublicationDispositions.Published : PipelinePublicationDispositions.Replayed), summary),
            GoldOutcome.SourceNotFound =>
                (new("gold", PipelineActivityTypes.Gold, PipelineActivityStatuses.Failed,
                    FailureCode: PipelineFailureCodes.SilverResultNotFound), null),
            GoldOutcome.LimitExceeded =>
                (new("gold", PipelineActivityTypes.Gold, PipelineActivityStatuses.Failed,
                    FailureCode: PipelineFailureCodes.GoldLimitExceeded), null),
            _ => throw new PipelineActivityException(PipelineActivityTypes.Gold,
                new InvalidOperationException("Gold returned an invalid processing result."))
        };
    }

    private static PipelineActivity CompletedSilver(string ingestionId, SilverResult result, string disposition)
    {
        if (result.IngestionId != ingestionId || result.RulesVersion != SilverResult.CurrentRulesVersion
            || result.Status is not (SilverResult.Completed or SilverResult.DocumentRejected))
        {
            throw new PipelineActivityException(PipelineActivityTypes.Silver,
                new InvalidOperationException("Silver returned an invalid committed result."));
        }

        return new($"silver:{ingestionId}", PipelineActivityTypes.Silver, PipelineActivityStatuses.Completed,
            ingestionId, new(result.IngestionId, result.RulesVersion), result.Status, PublicationDisposition: disposition);
    }

    private static PipelineActivity FailedSilver(string ingestionId, string code) =>
        new($"silver:{ingestionId}", PipelineActivityTypes.Silver, PipelineActivityStatuses.Failed,
            ingestionId, FailureCode: code);
}
