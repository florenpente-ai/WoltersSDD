using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using Microsoft.OpenApi;

namespace FiscalDataPlatform.Api;

internal static class GoldEndpoints
{
    private const string BasePath = "/api/gold/snapshots/" + GoldManifest.CurrentRulesVersion;
    private const string InstrumentationName = "FiscalDataPlatform.Gold";
    private static readonly ActivitySource Activities = new(InstrumentationName);
    private static readonly Meter Meter = new(InstrumentationName);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("gold.generation.duration", "ms");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("gold.generation.outcomes");
    private static readonly Counter<long> SelectedSources = Meter.CreateCounter<long>("gold.publication.sources");
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup(BasePath).WithTags("Gold");
        var generate = group.MapPost("", (Delegate)GenerateAsync)
            .Produces<GoldSummary>(StatusCodes.Status201Created)
            .Produces<GoldSummary>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status500InternalServerError);
        generate
            .AddOpenApiOperationTransformer(async (operation, context, token) =>
            {
                var schema = await context.GetOrCreateSchemaAsync(typeof(GoldRequest), cancellationToken: token);
                operation.RequestBody = new OpenApiRequestBody
                {
                    Required = true,
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/json"] = new() { Schema = schema }
                    }
                };
            });

        var snapshot = group.MapGroup("/{snapshotId}");
        MapRead<GoldSummary>(snapshot, "", result => result.Summary);
        MapRead<GoldAggregatesResponse>(snapshot, "/aggregates", GoldAggregatesResponse.From)
            .WithDescription("VAT buckets express the effective invoice percentage, rounded to 0.01 percentage point. " +
                "Zero net uses a null rate. Amounts and defined rates are fixed-scale decimal strings.");
        MapRead<GoldQualityResponse>(snapshot, "/quality", result => new(result.Summary.SnapshotId, result.Quality));
    }

    private static RouteHandlerBuilder MapRead<T>(RouteGroupBuilder snapshot, string pattern, Func<GoldSnapshot, T> view) =>
        snapshot.MapGet(pattern, (string snapshotId, HttpContext context) => ReadAsync(snapshotId, context, view))
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

    private static async Task<IResult> GenerateAsync(HttpContext context)
    {
        if (!LocalDevelopment.IsLoopback(context))
        {
            return Results.NotFound();
        }

        var token = context.RequestAborted;
        using var activity = Activities.StartActivity("gold.generate");
        var start = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            GoldManifest manifest;
            try
            {
                var request = await ReadRequestAsync(context.Request, token);
                manifest = GoldManifest.Create(GoldManifest.CurrentRulesVersion, request?.SilverRulesVersion, request?.IngestionIds);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                outcome = "invalid_request";
                return Results.Problem(statusCode: 400, title: "Invalid Gold manifest");
            }

            var processor = context.RequestServices.GetRequiredService<GoldProcessor>();
            var processing = await processor.ProcessAsync(manifest, token);
            if (processing.Summary is { } summary)
            {
                var location = $"{BasePath}/{summary.SnapshotId}";
                if (processing.Outcome == GoldOutcome.Published)
                {
                    outcome = "published";
                    SelectedSources.Add(summary.SourceCount);
                    return Results.Created(location, summary);
                }

                outcome = "replayed";
                context.Response.Headers.Location = location;
                return Results.Ok(summary);
            }

            if (processing.Outcome == GoldOutcome.LimitExceeded)
            {
                outcome = "limit_exceeded";
                return Results.Problem(statusCode: 413, title: "Gold processing limit exceeded");
            }

            if (processing.Outcome == GoldOutcome.SourceNotFound)
            {
                outcome = "source_not_found";
                return Results.Problem(statusCode: 404, title: "Selected Silver result not found",
                    extensions: new Dictionary<string, object?> { ["code"] = "silver_result_not_found" });
            }

            throw new InvalidOperationException("Unknown Gold outcome.");
        }
        catch (GoldLimitExceededException)
        {
            outcome = "limit_exceeded";
            return Results.Problem(statusCode: 413, title: "Gold processing limit exceeded");
        }
        catch (Exception exception) when (token.IsCancellationRequested && exception is OperationCanceledException or IOException)
        {
            outcome = "canceled";
            throw;
        }
        finally
        {
            activity?.SetTag("gold.outcome", outcome);
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            Outcomes.Add(1, tag);
            Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tag);
        }
    }

    private static async Task<GoldRequest?> ReadRequestAsync(HttpRequest request, CancellationToken token)
    {
        if (request.ContentLength > GoldManifest.MaxRequestBytes)
        {
            throw new GoldLimitExceededException();
        }

        var buffer = new byte[GoldManifest.MaxRequestBytes + 1];
        var received = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (received > GoldManifest.MaxRequestBytes)
        {
            throw new GoldLimitExceededException();
        }

        return request.HasJsonContentType()
            ? JsonSerializer.Deserialize<GoldRequest>(buffer.AsSpan(0, received), RequestOptions)
            : null;
    }

    private static async Task<IResult> ReadAsync<T>(string snapshotId, HttpContext context, Func<GoldSnapshot, T> view)
    {
        if (!LocalDevelopment.IsLoopback(context))
        {
            return Results.NotFound();
        }

        if (!BronzeIngestion.IsIngestionId(snapshotId))
        {
            return Results.Problem(statusCode: 400, title: "Invalid Gold snapshot ID");
        }

        var result = await context.RequestServices.GetRequiredService<GoldProcessor>().ReadAsync(snapshotId, context.RequestAborted);
        return result is null ? Results.Problem(statusCode: 404, title: "Gold snapshot not found") : Results.Ok(view(result));
    }

    internal sealed record GoldRequest(
        [property: JsonRequired] string SilverRulesVersion, [property: JsonRequired] string[] IngestionIds);
    private sealed record GoldQualityResponse(string SnapshotId, GoldQuality Quality);
}
