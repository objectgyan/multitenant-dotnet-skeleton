using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Skeleton.AI;
using Skeleton.Api;
using Skeleton.Api.Chat;
using Skeleton.Api.Exports;
using Skeleton.Api.Webhooks;
using Skeleton.Infrastructure.Security;
using Skeleton.Infrastructure.Telemetry;

var builder = WebApplication.CreateBuilder(args);

// Session signing keys and other platform secrets, from Key Vault in Azure.
builder.Configuration.AddPlatformSecrets();

if (args is [MigrateCommand.Name])
{
    return await MigrateCommand.RunAsync(builder.Configuration, builder.Environment.IsDevelopment(), CancellationToken.None);
}

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
builder.Services.AddSkeleton(builder.Configuration, builder.Environment);

// Requests and model calls. Request spans carry the path (session IDs, no content); the model
// layer records tenant, tokens and outcome only.
builder.Services.AddSkeletonTelemetry(builder.Configuration, "skeleton-api", ModelTelemetry.SourceName)
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation())
    .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation());

var app = builder.Build();

app.Services.EnsureConfigured();

if (app.Environment.IsDevelopment())
{
    await app.Services.PrepareDevelopmentDatabaseAsync(app.Configuration, CancellationToken.None);
}

await app.Services.EnsureRowLevelSecurityAppliesAsync(CancellationToken.None);

// "export-link": prints a signed download link to one tenant's export, then exits.
if (args is [ExportLinkCommand.Name, ..])
{
    return await ExportLinkCommand.RunAsync(app.Services, app.Configuration, app.Environment.IsDevelopment(), args[1..], Console.Out, CancellationToken.None);
}

if (app.Configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
{
    app.UseForwardedHeaders();
}

// After forwarded headers, so the per-address limit sees the client's address, not the proxy's.
app.UseRateLimiter();

app.UseCors();
app.MapHealthChecks("/healthz");
app.MapChatSessions();
app.MapWorkshopWebhooks();
app.MapExportLinks();

await app.RunAsync();
return 0;

// Visible to WebApplicationFactory in the integration tests.
public partial class Program;
