using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Skeleton.Infrastructure.Telemetry;

// OpenTelemetry for the API: traces and metrics from the sources each host names,
// and logs, exported to Application Insights when a connection string is configured. What's
// exported holds IDs, intents, counts and durations only. Logs export their
// template and parameters, not a formatted message, and the model layer records no content.
public static class SkeletonTelemetry
{
    // Set by the deployment (infra). Ingestion signs in with the managed identity, so the
    // connection string only names the resource.
    public const string ConnectionStringSetting = "APPLICATIONINSIGHTS_CONNECTION_STRING";

    public static OpenTelemetryBuilder AddSkeletonTelemetry(
        this IServiceCollection services, IConfiguration configuration, string serviceName, params string[] sources)
    {
        var telemetry = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing.AddSource(sources))
            .WithMetrics(metrics => metrics.AddMeter(sources))
            .WithLogging(logging => { }, options =>
            {
                options.IncludeFormattedMessage = false;
                options.IncludeScopes = false;
            });

        if (configuration[ConnectionStringSetting] is { Length: > 0 } connectionString)
        {
            telemetry.UseAzureMonitorExporter(exporter =>
            {
                exporter.ConnectionString = connectionString;
                exporter.Credential = new DefaultAzureCredential();
            });
        }

        return telemetry;
    }
}
