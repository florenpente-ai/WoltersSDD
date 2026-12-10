using System.Diagnostics;
using FiscalDataPlatform.Application.Pipeline;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace FiscalDataPlatform.Api;

internal sealed partial class RequestExceptionHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<RequestExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var activityType = exception is PipelineActivityException pipelineFailure
            ? pipelineFailure.ActivityType
            : null;
        LogUnexpectedRequestFailure(logger, GetTraceId(httpContext), activityType);

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = new ProblemDetails
            {
                Type = "about:blank",
                Title = "Internal Server Error",
                Status = StatusCodes.Status500InternalServerError,
                Extensions = activityType is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?> { ["activityType"] = activityType }
            }
        });

        // A client that does not accept JSON still gets a handled 500 with no body.
        return true;
    }

    internal static string GetTraceId(HttpContext context) =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity
            ? activity.TraceId.ToString()
            : context.TraceIdentifier;

    [LoggerMessage(EventId = 1, EventName = "UnexpectedRequestFailure", Level = LogLevel.Error,
        Message = "Unexpected request failure. Trace ID: {TraceId}. Activity type: {ActivityType}")]
    private static partial void LogUnexpectedRequestFailure(ILogger logger, string traceId, string? activityType);
}
