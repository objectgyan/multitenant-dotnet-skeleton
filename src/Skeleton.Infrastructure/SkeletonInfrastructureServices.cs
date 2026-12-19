using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Skeleton.Core.Conversation;
using Skeleton.Core.Exports;
using Skeleton.Core.Idempotency;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Security;
using Skeleton.Infrastructure.Storage;

namespace Skeleton.Infrastructure;

// The Postgres implementations of every tenant data port, and the tenant stores. The connection
// must use an app role (NOSUPERUSER NOBYPASSRLS, owning nothing), never the owner; the API and
// the worker both check it at startup (SkeletonDbContextFactory.EnsureRowLevelSecurityAppliesAsync).
public static class SkeletonInfrastructureServices
{
    public static IServiceCollection AddSkeletonPostgres(this IServiceCollection services, PostgresSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        services.TryAddSingleton(TimeProvider.System);
        // Built by the container, so the container disposes it, and its connection pool, with the host.
        services.AddSingleton(_ => new SkeletonDbContextFactory(settings));
        services.TryAddSingleton<PostgresTenantDirectory>();
        services.TryAddSingleton<ITenantDirectory>(provider => provider.GetRequiredService<PostgresTenantDirectory>());
        services.TryAddSingleton<ITenantSettingsSource>(provider => provider.GetRequiredService<PostgresTenantDirectory>());
        services.TryAddSingleton<IChatSessionRegistry, PostgresChatSessionRegistry>();
        services.TryAddSingleton<IConversationStore, PostgresConversationStore>();
        services.TryAddSingleton<TenantSettingsStore>();

        // Shared by every replica, so a tenant's model budget is one budget, not one per replica.
        services.TryAddSingleton<ITenantTokenBudget, PostgresTenantTokenBudget>();

        // The async paths (README checkpoints 12 to 15).
        services.TryAddSingleton<ITenantCatalog, PostgresTenantCatalog>();
        services.TryAddSingleton<IWebhookInbox, PostgresWebhookInbox>();
        services.TryAddSingleton<IBookingConfirmations, PostgresBookingConfirmations>();
        services.TryAddSingleton<IBookingExports, PostgresBookingExports>();
        services.TryAddSingleton<IIdempotencyStore, PostgresIdempotencyStore>();
        services.TryAddSingleton<ITenantRetention, PostgresTenantRetention>();
        return services;
    }

    // Files, secrets and the cache, all keyed by the TenantContext. Blob storage and Key Vault are
    // registered when configured: a connection string locally (Azurite), the service URI with
    // managed identity in Azure. Development without a tenant vault reads tenant secrets from
    // user-secrets (ConfigurationTenantSecrets).
    public static IServiceCollection AddTenantStores(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddMemoryCache();
        services.TryAddSingleton<ITenantCache, MemoryTenantCache>();

        if (configuration["Storage:ConnectionString"] is { Length: > 0 } storageConnection)
        {
            services.TryAddSingleton<ITenantFileStore>(new BlobTenantFileStore(new BlobServiceClient(storageConnection)));
        }
        else if (configuration["Storage:ServiceUri"] is { Length: > 0 } storageUri)
        {
            services.TryAddSingleton<ITenantFileStore>(new BlobTenantFileStore(new BlobServiceClient(new Uri(storageUri), new DefaultAzureCredential())));
        }

        if (configuration["KeyVault:Uri"] is { Length: > 0 } vaultUri)
        {
            services.TryAddSingleton<ITenantSecrets>(new KeyVaultTenantSecrets(new SecretClient(new Uri(vaultUri), new DefaultAzureCredential())));
        }
        else if (isDevelopment)
        {
            services.TryAddSingleton<ITenantSecrets>(new ConfigurationTenantSecrets(configuration));
        }

        return services;
    }
}
