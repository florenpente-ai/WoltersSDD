using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using FiscalDataPlatform.Application.Bronze;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace FiscalDataPlatform.Api;

internal static class BronzeEndpoints
{
    private const string BasePath = "/api/bronze/ingestions";
    private const string BinaryContentType = "application/octet-stream";
    private const int DefaultMaxUploadBytes = 10 * 1024 * 1024;
    private const string InstrumentationName = "FiscalDataPlatform.Bronze";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly ActivitySource Activities = new(InstrumentationName);
    private static readonly Meter Meter = new(InstrumentationName);
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("bronze.requests");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("bronze.request.duration", "ms");
    private static readonly Counter<long> UploadedBytes = Meter.CreateCounter<long>("bronze.upload.bytes", "By");

    internal static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        var maxUploadBytes = configuration.GetValue<long?>("Bronze:MaxUploadBytes") ?? DefaultMaxUploadBytes;
        if (maxUploadBytes <= 0)
        {
            throw new InvalidOperationException("Bronze:MaxUploadBytes must be positive.");
        }

        services.AddSingleton(provider =>
            new BronzeIngestion(provider.GetRequiredService<IBronzeStore>(), TimeProvider.System, maxUploadBytes));
    }

    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup(BasePath).AddEndpointFilter(ObserveLocalRequestAsync);
        routes.MapPost("", (Delegate)UploadAsync);
        routes.MapGet("/{ingestionId}", ReadMetadataAsync);
        routes.MapGet("/{ingestionId}/content", ReadContentAsync);
    }

    private static async Task<IResult> UploadAsync(HttpContext context)
    {
        var request = context.Request;
        if (!TryDecodeFileName(request.Headers["X-Invoice-Filename"], out var fileName)
            || request.Headers["Idempotency-Key"] is not { Count: 1 } key
            || !BronzeIngestion.IsSafeFileName(fileName) || !BronzeIngestion.IsImportKey(key[0]!))
        {
            return Problem(400, "Invalid upload headers");
        }

        var coding = request.Headers.ContentEncoding;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals(BinaryContentType, StringComparison.OrdinalIgnoreCase)
            || (coding.Count != 0 && (coding.Count != 1
                || !string.Equals(coding[0], "identity", StringComparison.OrdinalIgnoreCase))))
        {
            return Problem(415, "Unsupported upload format");
        }

        var ingestion = context.RequestServices.GetRequiredService<BronzeIngestion>();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            // The ingestion bounds decoded bytes. Kestrel also counts chunk framing on HTTP/1.1.
            if (context.Request.ContentLength is null)
            {
                limit.MaxRequestBodySize = null;
            }
            else if (context.Request.ContentLength <= ingestion.MaxUploadBytes)
            {
                limit.MaxRequestBodySize = ingestion.MaxUploadBytes;
            }
        }

        BronzeUpload result;
        try
        {
            result = await ingestion.UploadAsync(fileName, key[0]!, request.Body, request.ContentLength,
                context.RequestAborted);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Problem(413, "Upload exceeds the configured limit");
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 400 && !context.RequestAborted.IsCancellationRequested)
        {
            return Problem(400, "Invalid upload body");
        }

        if (result.Metadata is { } metadata)
        {
            UploadedBytes.Add(metadata.SizeBytes, new KeyValuePair<string, object?>("format", metadata.Format));
        }

        return result.Outcome switch
        {
            BronzeOutcome.Created => Results.Created($"{BasePath}/{result.Metadata!.IngestionId}", result.Metadata),
            BronzeOutcome.Replayed => Results.Ok(result.Metadata),
            BronzeOutcome.Conflict => Problem(409, "Import key conflicts with an existing ingestion"),
            BronzeOutcome.InvalidInput => Problem(400, "Invalid upload headers"),
            BronzeOutcome.UnsupportedFormat => Problem(415, "Unsupported upload format"),
            BronzeOutcome.TooLarge => Problem(413, "Upload exceeds the configured limit"),
            _ => throw new InvalidOperationException("Unknown Bronze upload outcome.")
        };
    }

    private static async Task<IResult> ReadMetadataAsync(string ingestionId, HttpContext context)
    {
        if (!BronzeIngestion.IsIngestionId(ingestionId))
        {
            return Problem(400, "Invalid ingestion ID");
        }

        var ingestion = context.RequestServices.GetRequiredService<BronzeIngestion>();
        var metadata = await ingestion.ReadMetadataAsync(ingestionId, context.RequestAborted);
        return metadata is null ? Problem(404, "Ingestion not found") : Results.Ok(metadata);
    }

    private static async Task<IResult> ReadContentAsync(string ingestionId, HttpContext context)
    {
        if (!BronzeIngestion.IsIngestionId(ingestionId))
        {
            return Problem(400, "Invalid ingestion ID");
        }

        var ingestion = context.RequestServices.GetRequiredService<BronzeIngestion>();
        var content = await ingestion.OpenContentAsync(ingestionId, context.RequestAborted);
        if (content is null)
        {
            return Problem(404, "Ingestion not found");
        }

        context.Response.ContentLength = content.Metadata.SizeBytes;
        return Results.Stream(content.Stream, BinaryContentType, $"{ingestionId}.{content.Metadata.Format}");
    }

    private static async ValueTask<object?> ObserveLocalRequestAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        if (!LocalDevelopment.IsLoopback(invocation.HttpContext))
        {
            return Results.NotFound();
        }

        using var activity = Activities.StartActivity("bronze.request");
        var start = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var result = await next(invocation);
            outcome = (result as IStatusCodeHttpResult)?.StatusCode switch
            {
                200 => "ok",
                201 => "created",
                400 => "invalid",
                404 => "not_found",
                409 => "conflict",
                413 => "too_large",
                415 => "unsupported",
                _ => "ok"
            };
            return result;
        }
        catch (Exception exception) when (invocation.HttpContext.RequestAborted.IsCancellationRequested
            && exception is OperationCanceledException or IOException)
        {
            outcome = "canceled";
            throw;
        }
        finally
        {
            activity?.SetTag("bronze.outcome", outcome);
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            Requests.Add(1, tag);
            Duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, tag);
        }
    }

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    private static bool TryDecodeFileName(Microsoft.Extensions.Primitives.StringValues values, out string decoded)
    {
        decoded = "";
        if (values is not { Count: 1 } || values[0] is not { Length: > 0 and <= 765 } value)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[value.Length];
        var length = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.' or '_' or '~')
            {
                bytes[length++] = (byte)character;
            }
            else if (character == '%' && index + 2 < value.Length
                && Uri.IsHexDigit(value[index + 1]) && Uri.IsHexDigit(value[index + 2]))
            {
                bytes[length++] = (byte)(Uri.FromHex(value[index + 1]) * 16 + Uri.FromHex(value[index + 2]));
                index += 2;
            }
            else
            {
                return false;
            }
        }

        try
        {
            decoded = StrictUtf8.GetString(bytes[..length]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
