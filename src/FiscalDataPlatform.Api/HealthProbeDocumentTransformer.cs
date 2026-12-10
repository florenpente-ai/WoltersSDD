using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace FiscalDataPlatform.Api;

internal sealed class HealthProbeDocumentTransformer : IOpenApiDocumentTransformer
{
    internal const string LivenessPath = "/health/live";
    internal const string ReadinessPath = "/health/ready";

    public Task TransformAsync(
        OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Paths[LivenessPath] = CreateProbe("Check process liveness", new OpenApiResponses
        {
            ["200"] = new OpenApiResponse { Description = "The process is responding." }
        });

        document.Paths[ReadinessPath] = CreateProbe("Check readiness", new OpenApiResponses
        {
            ["200"] = new OpenApiResponse { Description = "The host is ready." },
            ["503"] = new OpenApiResponse { Description = "A readiness check failed." }
        });

        return Task.CompletedTask;
    }

    private static OpenApiPathItem CreateProbe(string summary, OpenApiResponses responses)
    {
        var path = new OpenApiPathItem();
        path.AddOperation(HttpMethod.Get, new OpenApiOperation { Summary = summary, Responses = responses });
        return path;
    }
}
