using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Skeleton.Core.Exports;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;
using Skeleton.Infrastructure;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Worker;

// The worker's services: the same Postgres ports and tenant stores as the API, reached as the
// worker's own app role, and the tenant jobs (README checkpoint 12). A job never runs with
// broader credentials than a request: the worker connects as a role row-level security applies
// to, it refuses the owner's connection outside Development, and startup checks the role.
public static class WorkerServices
{
    public const string DatabaseConnection = "Skeleton";
    public const string MigrationsConnection = "SkeletonMigrations";

    public static IServiceCollection AddSkeletonWorker(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var isDevelopment = environment.IsDevelopment();

        // The owner's connection is for migrations, which only the migrate job runs in Azure. A
        // worker that held it could be pointed at it "for convenience" and skip every policy.
        if (!isDevelopment && !string.IsNullOrEmpty(configuration.GetConnectionString(MigrationsConnection)))
        {
            throw new InvalidOperationException($"The worker never holds the owner's connection: remove ConnectionStrings:{MigrationsConnection}.");
        }

        var postgres = PostgresSettings.From(configuration, DatabaseConnection, isDevelopment)
            ?? throw new InvalidOperationException($"ConnectionStrings:{DatabaseConnection} must be configured, as the worker's own role (docker compose locally; Entra ID in Azure).");

        services.TryAddSingleton(TimeProvider.System);
        services.AddSkeletonPostgres(postgres);
        services.AddTenantStores(configuration, isDevelopment);
        services.AddSingleton(_ => ExportLinkKeys.From(configuration, isDevelopment));
        services.AddSingleton<ExportLinkService>();

        services.AddSingleton(provider => new TenantJobRunner(
            provider.GetRequiredService<ITenantCatalog>(),
            provider.GetRequiredService<TimeProvider>(),
            configuration.GetValue("Jobs:PerTenantLimit", TenantJobRunner.DefaultPerTenantLimit)));
        services.AddSingleton<WebhookEventJob>();
        services.AddSingleton(provider => new BookingExportJob(provider.GetRequiredService<IBookingExports>(), FileStore(provider), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new RetentionJob(provider.GetRequiredService<ITenantRetention>(), FileStore(provider), provider.GetRequiredService<TimeProvider>()));
        return services;
    }

    public static IServiceCollection AddTenantJobs(this IServiceCollection services, IConfiguration configuration)
    {
        foreach (var job in new[] { typeof(WebhookEventJob), typeof(BookingExportJob), typeof(RetentionJob) })
        {
            services.AddSingleton<IHostedService>(provider => new TenantJobService(
                (ITenantJob)provider.GetRequiredService(job),
                provider.GetRequiredService<TenantJobRunner>(),
                configuration,
                provider.GetRequiredService<ILogger<TenantJobService>>()));
        }

        return services;
    }

    // Before any job runs: in Development, the schema is brought up to date and the worker's role
    // granted its table access, as the API does for its own; then, everywhere, the role is checked.
    public static async Task PrepareAsync(this IServiceProvider services, IConfiguration configuration, IHostEnvironment environment, CancellationToken cancellationToken)
    {
        if (environment.IsDevelopment() && PostgresSettings.From(configuration, MigrationsConnection, isDevelopment: true) is { } owner)
        {
            var role = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString(DatabaseConnection)).Username
                ?? throw new InvalidOperationException($"ConnectionStrings:{DatabaseConnection} must name the worker's role.");
            await DatabaseMigrator.MigrateAsync(owner, [role], cancellationToken);
        }

        await services.GetRequiredService<SkeletonDbContextFactory>().EnsureRowLevelSecurityAppliesAsync(cancellationToken);
        _ = services.GetRequiredService<BookingExportJob>();
        _ = services.GetRequiredService<ExportLinkKeys>();
    }

    private static ITenantFileStore FileStore(IServiceProvider provider) =>
        provider.GetService<ITenantFileStore>()
            ?? throw new InvalidOperationException("The worker writes exports to Blob storage: set Storage:ServiceUri (Storage:ConnectionString locally).");
}
