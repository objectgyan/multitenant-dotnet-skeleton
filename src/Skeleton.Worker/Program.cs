using Skeleton.Infrastructure.Telemetry;
using Skeleton.Worker;

// No platform secrets: the worker signs nothing, so it reads no Key Vault.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSkeletonWorker(builder.Configuration, builder.Environment);
builder.Services.AddTenantJobs(builder.Configuration);
builder.Services.AddSkeletonTelemetry(builder.Configuration, "skeleton-worker", WorkerTelemetry.SourceName);

using var host = builder.Build();
await host.Services.PrepareAsync(builder.Configuration, builder.Environment, CancellationToken.None);
await host.RunAsync();
