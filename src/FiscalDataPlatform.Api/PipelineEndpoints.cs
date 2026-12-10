using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Pipeline;
using Microsoft.OpenApi;

namespace FiscalDataPlatform.Api;

internal static partial class PipelineEndpoints
{
    private const string Route = "/api/pipelines/bronze-silver-gold";
    private const string InstrumentationName = "FiscalDataPlatform.Pipeline";
    private static readonly ActivitySource Activities = new(InstrumentationName);
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    internal static void AddServices(IServiceCollection services) => services.AddSingleton<PipelineOrchestrator>();

    internal static void Map(WebApplication app)
    {
        var route = app.MapPost(Route, (Delegate)ExecuteAsync)
            .WithTags("Pipeline")
            .Produces<PipelineExecution>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        route.AddOpenApiOperationTransformer(async (operation, context, token) =>
        {
            operation.Description = "The request accepts only the case-sensitive ingestionIds property. "
                + "Completed Silver and Gold activities report publicationDisposition as published or replayed. "
                + "Failed and blocked activities omit publicationDisposition.";
            var schema = await context.GetOrCreateSchemaAsync(typeof(PipelineRequestBody), cancellationToken: token);
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = schema }
                }
            };
        });
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, ILogger<Program> logger)
    {
        if (!LocalDevelopment.IsLoopback(context))
        {
            return Results.NotFound();
        }

        var cancellationToken = context.RequestAborted;
        PipelineRequest pipelineRequest;
        try
        {
            var request = await ReadRequestAsync(context.Request, cancellationToken);
            pipelineRequest = PipelineRequest.Create(request?.IngestionIds);
        }
        catch (GoldLimitExceededException)
        {
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Pipeline selection exceeds the supported limit");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid pipeline request");
        }

        using var activity = Activities.StartActivity("pipeline.execute");
        var correlationId = RequestExceptionHandler.GetTraceId(context);
        var execution = await context.RequestServices.GetRequiredService<PipelineOrchestrator>()
            .ExecuteAsync(pipelineRequest, correlationId, cancellationToken);

        activity?.SetTag("pipeline.status", execution.Status);
        LogExecutionFinished(logger, correlationId, execution.Status, execution.Activities.Count);
        return Results.Ok(execution);
    }

    private static async Task<PipelineRequestBody?> ReadRequestAsync(HttpRequest request, CancellationToken token)
    {
        if (request.ContentLength > GoldManifest.MaxRequestBytes)
        {
            throw new GoldLimitExceededException();
        }

        var buffer = new byte[GoldManifest.MaxRequestBytes + 1];
        var received = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        if (received > GoldManifest.MaxRequestBytes)
        {
            throw new GoldLimitExceededException();
        }

        if (!request.HasJsonContentType())
        {
            return null;
        }

        return JsonSerializer.Deserialize<PipelineRequestBody>(buffer.AsSpan(0, received), RequestOptions);
    }

    [LoggerMessage(EventId = 1, EventName = "PipelineExecutionFinished", Level = LogLevel.Information,
        Message = "Pipeline execution finished. Correlation ID: {CorrelationId}. Status: {Status}. Activity count: {ActivityCount}")]
    private static partial void LogExecutionFinished(
        ILogger logger, string correlationId, string status, int activityCount);

    internal sealed record PipelineRequestBody([property: JsonRequired] string?[]? IngestionIds);
}
