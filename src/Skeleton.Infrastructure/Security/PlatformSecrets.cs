using Azure.Core;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Configuration;

namespace Skeleton.Infrastructure.Security;

// Platform secrets (the session signing keys) come from the platform Key Vault into
// configuration. It's a separate vault from the tenants' own secrets ("tenant-<id>--<name>",
// read one at a time through ITenantSecrets), so loading platform configuration never loads
// any tenant's secret. Only secrets named "platform--..."
// are loaded, in case one is ever stored in the wrong vault.
// "platform--SessionTokens--Keys--k1" becomes "SessionTokens:Keys:k1".
public sealed class PlatformSecrets : KeyVaultSecretManager
{
    public const string Prefix = "platform--";

    public override bool Load(SecretProperties secret) =>
        secret.Name.StartsWith(Prefix, StringComparison.Ordinal) && secret.Name.Length > Prefix.Length;

    public override string GetKey(KeyVaultSecret secret) =>
        secret.Name[Prefix.Length..].Replace("--", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);

    // The secret name for a configuration key, for scripts and docs: "SessionTokens:CurrentKeyId" ->
    // "platform--SessionTokens--CurrentKeyId".
    public static string SecretName(string configurationKey) =>
        Prefix + configurationKey.Replace(ConfigurationPath.KeyDelimiter, "--", StringComparison.Ordinal);
}

public static class PlatformSecretsConfiguration
{
    public const string VaultUriKey = "KeyVault:PlatformUri";

    // Adds the platform secrets when KeyVault:PlatformUri is set, signing in with the managed identity.
    // Read once at startup: after rotating a key, restart the apps.
    public static IConfigurationBuilder AddPlatformSecrets(this IConfigurationManager configuration, TokenCredential? credential = null)
    {
        if (configuration[VaultUriKey] is { Length: > 0 } vault)
        {
            configuration.AddAzureKeyVault(
                new SecretClient(new Uri(vault), credential ?? new DefaultAzureCredential()),
                new AzureKeyVaultConfigurationOptions { Manager = new PlatformSecrets() });
        }

        return configuration;
    }
}
