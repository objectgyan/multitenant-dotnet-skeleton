using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;

namespace Skeleton.Infrastructure.Tenancy;

// Tenant profiles from their stored settings, cached for a minute under a tenant-scoped key, so
// a settings change shows up within a minute and one tenant's entry can never answer for another.
public sealed class CachedTenantProfiles(ITenantSettingsSource settings, ITenantCache cache) : ITenantProfiles
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private const string Key = "profile";

    public async Task<TenantProfile?> FindAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var profile = await cache.GetOrCreateAsync<TenantProfile?>(
            tenant,
            Key,
            async token => (await settings.LoadSettingsAsync(tenant, token).ConfigureAwait(false))?.ToProfile(),
            Lifetime,
            cancellationToken).ConfigureAwait(false);

        return profile is not null && profile.Record.Id == tenant.TenantId
            ? profile
            : null;
    }
}
