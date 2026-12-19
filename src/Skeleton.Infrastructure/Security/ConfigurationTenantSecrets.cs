using Microsoft.Extensions.Configuration;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Security;

// Tenant secrets from configuration, for Development without a tenant Key Vault: user-secrets
// "TenantSecrets:<tenant>:<name>", such as "TenantSecrets:shop-northside:webhook-signing-key".
// The tenant part comes from the TenantContext, and the name is checked the same way as for Key
// Vault, so it behaves like KeyVaultTenantSecrets. Never used outside Development.
public sealed class ConfigurationTenantSecrets(IConfiguration configuration) : ITenantSecrets
{
    public const string Section = "TenantSecrets";

    public Task<string?> GetAsync(TenantContext tenant, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        _ = TenantStorageNames.Secret(tenant, name);
        var value = configuration[ConfigurationPath.Combine(Section, tenant.TenantId.Value, name)];
        return Task.FromResult(string.IsNullOrEmpty(value) ? null : value);
    }
}
