using Skeleton.Infrastructure.Security;
using Skeleton.Infrastructure.Telemetry;
using Skeleton.Worker;

var builder = Host.CreateApplicationBuilder(args);

// Export link keys and other platform secrets, from Key Vault in Azure.
builder.Configuration.AddPlatformSecrets();
builder.Services.AddSkeletonWorker(builder.Configuration, builder.Environment);
builder.Services.AddSkeletonTelemetry(builder.Configuration, "skeleton-worker", WorkerTelemetry.SourceName);

var command = args is [ExportLinkCommand.Name, ..];
if (!command)
{
    builder.Services.AddTenantJobs(builder.Configuration);
}

using var host = builder.Build();
await host.Services.PrepareAsync(builder.Configuration, builder.Environment, CancellationToken.None);

if (command)
{
    return await ExportLinkCommand.RunAsync(host.Services, builder.Configuration, builder.Environment.IsDevelopment(), args[1..], Console.Out, CancellationToken.None);
}

await host.RunAsync();
return 0;
