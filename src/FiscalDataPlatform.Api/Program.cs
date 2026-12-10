using FiscalDataPlatform.Api;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Pipeline;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.Logging.Console;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
const string hostingDiagnostics = "Microsoft.AspNetCore.Hosting.Diagnostics";
builder.Logging.AddFilter(hostingDiagnostics, LogLevel.Warning);
builder.Logging.AddFilter<ConsoleLoggerProvider>(hostingDiagnostics, LogLevel.Warning);
builder.Services.AddHttpLogging(options =>
{
    options.LoggingFields = HttpLoggingFields.RequestMethod
        | HttpLoggingFields.ResponseStatusCode | HttpLoggingFields.Duration;
    options.CombineLogs = true;
});

builder.Services.AddHealthChecks();
builder.Services.AddExceptionHandler<RequestExceptionHandler>();
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["traceId"] = RequestExceptionHandler.GetTraceId(context.HttpContext));

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenApi(options => options.AddDocumentTransformer<HealthProbeDocumentTransformer>());
    StorageServices.Add(builder.Services, builder.Configuration);
    BronzeEndpoints.AddServices(builder.Services, builder.Configuration);
    SilverEndpoints.AddServices(builder.Services, builder.Configuration);
    builder.Services.AddSingleton<GoldProcessor>();
    PipelineEndpoints.AddServices(builder.Services);
}

var app = builder.Build();

app.UseHttpLogging();
app.UseExceptionHandler();

var getOnly = new HttpMethodMetadata([HttpMethods.Get]);
app.MapHealthChecks(HealthProbeDocumentTransformer.LivenessPath, new HealthCheckOptions
{
    Predicate = _ => false
}).WithMetadata(getOnly);

app.MapHealthChecks(HealthProbeDocumentTransformer.ReadinessPath, new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
}).WithMetadata(getOnly);

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    BronzeEndpoints.Map(app);
    SilverEndpoints.Map(app);
    GoldEndpoints.Map(app);
    PipelineEndpoints.Map(app);
}

app.Run();

public partial class Program;
