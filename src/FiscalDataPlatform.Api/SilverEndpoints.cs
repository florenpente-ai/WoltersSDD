using System.Diagnostics;
using System.Diagnostics.Metrics;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Silver;
using Microsoft.AspNetCore.Http.Features;

namespace FiscalDataPlatform.Api;

internal static class SilverEndpoints
{
    private const string BasePath = "/api/silver/ingestions";
    private const string InstrumentationName = "FiscalDataPlatform.Silver";
    private static readonly ActivitySource Activities = new(InstrumentationName);
    private static readonly Meter Meter = new(InstrumentationName);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("silver.processing.duration", "ms");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("silver.processing.outcomes");
    private static readonly Counter<long> Records = Meter.CreateCounter<long>("silver.processing.records");

    internal static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        var maxBytes = configuration.GetValue<int?>("Silver:MaxInputBytes") ?? SilverProcessor.DefaultMaxInputBytes;
        var maxRecords = configuration.GetValue<int?>("Silver:MaxRecords") ?? SilverProcessor.DefaultMaxRecords;
        if (maxBytes is < 1 or > SilverProcessor.DefaultMaxInputBytes)
        {
            throw new InvalidOperationException("Silver:MaxInputBytes is outside the supported range.");
        }

        if (maxRecords is < 1 or > SilverProcessor.DefaultMaxRecords)
        {
            throw new InvalidOperationException("Silver:MaxRecords is outside the supported range.");
        }

        services.AddSingleton(provider => new SilverProcessor(provider.GetRequiredService<BronzeIngestion>(),
            provider.GetRequiredService<ISilverResultStore>(), maxBytes, maxRecords));
    }

    internal static void Map(WebApplication app)
    {
        var route = $"{BasePath}/{{ingestionId}}/processing/{SilverResult.CurrentRulesVersion}";
        app.MapPost(route, ProcessAsync);
        app.MapGet(route, ReadAsync);
    }

    private static async Task<IResult> ProcessAsync(string ingestionId, HttpContext context)
    {
        if (!LocalDevelopment.IsLoopback(context))
        {
            return Results.NotFound();
        }

        if (!BronzeIngestion.IsIngestionId(ingestionId)
            || context.Request.ContentLength > 0
            || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            return Problem(400, "Invalid Silver processing request");
        }

        var processor = context.RequestServices.GetRequiredService<SilverProcessor>();
        using var activity = Activities.StartActivity("silver.process");
        var start = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var processing = await processor.ProcessAsync(ingestionId, context.RequestAborted);
            outcome = processing.Result?.Status ?? processing.Outcome switch
            {
                SilverOutcome.SourceNotFound => "source_not_found",
                SilverOutcome.IntegrityMismatch => "integrity_mismatch",
                SilverOutcome.TooLarge => "limit_exceeded",
                _ => "error"
            };
            if (processing.Result is { } result)
            {
                var location = $"{BasePath}/{ingestionId}/processing/{SilverResult.CurrentRulesVersion}";
                context.Response.Headers.Location = location;
                if (result.Status == SilverResult.DocumentRejected)
                {
                    return Problem(422, "Invalid invoice document", "invalid_document");
                }

                var summary = new { result.IngestionId, result.RulesVersion, result.SourceSha256, result.Status, result.Counts };
                if (processing.Outcome == SilverOutcome.Published)
                {
                    var counts = result.Counts!;
                    Records.Add(counts.Accepted, new KeyValuePair<string, object?>("decision", "accepted"));
                    Records.Add(counts.Duplicates, new KeyValuePair<string, object?>("decision", "duplicate"));
                    Records.Add(counts.Rejected, new KeyValuePair<string, object?>("decision", "rejected"));
                    return Results.Created(location, summary);
                }

                return Results.Ok(summary);
            }

            return processing.Outcome switch
            {
                SilverOutcome.SourceNotFound => Problem(404, "Bronze ingestion not found"),
                SilverOutcome.IntegrityMismatch => Problem(422, "Bronze integrity check failed", "bronze_integrity_mismatch"),
                SilverOutcome.TooLarge => Problem(413, "Source exceeds the Silver processing limit"),
                _ => throw new InvalidOperationException("Unknown Silver processing outcome.")
            };
        }
        catch (Exception exception) when (context.RequestAborted.IsCancellationRequested
            && exception is OperationCanceledException or IOException)
        {
            outcome = "canceled";
            throw;
        }
        finally
        {
            activity?.SetTag("silver.outcome", outcome);
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            Outcomes.Add(1, tag);
            Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tag);
        }
    }

    private static async Task<IResult> ReadAsync(string ingestionId, HttpContext context)
    {
        if (!LocalDevelopment.IsLoopback(context))
        {
            return Results.NotFound();
        }

        if (!BronzeIngestion.IsIngestionId(ingestionId))
        {
            return Problem(400, "Invalid ingestion ID");
        }

        var processor = context.RequestServices.GetRequiredService<SilverProcessor>();
        var result = await processor.ReadAsync(ingestionId, context.RequestAborted);
        return result is null ? Problem(404, "Silver result not found") : Results.Ok(result);
    }

    private static IResult Problem(int status, string title, string? code = null) =>
        Results.Problem(statusCode: status, title: title,
            extensions: code is null ? null : new Dictionary<string, object?> { ["code"] = code });
}
