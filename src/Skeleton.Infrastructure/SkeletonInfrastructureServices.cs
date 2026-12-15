using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;

namespace Skeleton.Infrastructure;

// The Postgres implementations of every tenant data port. The connection must use the app role
// (NOSUPERUSER NOBYPASSRLS), never the owner; the API checks it at startup
// (SkeletonDbContextFactory.EnsureRowLevelSecurityAppliesAsync).
public static class SkeletonInfrastructureServices
{
    public static IServiceCollection AddSkeletonPostgres(this IServiceCollection services, PostgresSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new SkeletonDbContextFactory(settings));
        services.TryAddSingleton<PostgresTenantDirectory>();
        services.TryAddSingleton<ITenantDirectory>(provider => provider.GetRequiredService<PostgresTenantDirectory>());
        services.TryAddSingleton<ITenantSettingsSource>(provider => provider.GetRequiredService<PostgresTenantDirectory>());
        services.TryAddSingleton<IChatSessionRegistry, PostgresChatSessionRegistry>();
        services.TryAddSingleton<IConversationStore, PostgresConversationStore>();
        services.TryAddSingleton<TenantSettingsStore>();

        // Shared by every replica, so a tenant's model budget is one budget, not one per replica.
        services.TryAddSingleton<ITenantTokenBudget, PostgresTenantTokenBudget>();
        return services;
    }
}
