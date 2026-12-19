using Azure;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using Skeleton.Core.Tenancy;
using Microsoft.Extensions.Caching.Memory;

namespace Skeleton.Infrastructure.Storage;

// One Blob container per tenant, named from the TenantContext (TenantStorageNames.Container);
// callers give only a validated path inside it.
public sealed class BlobTenantFileStore(BlobServiceClient service) : ITenantFileStore
{
    public async Task WriteAsync(TenantContext tenant, string path, Stream content, CancellationToken cancellationToken)
    {
        var container = service.GetBlobContainerClient(TenantStorageNames.Container(tenant));
        await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        await container.GetBlobClient(TenantStorageNames.BlobPath(path)).UploadAsync(content, overwrite: true, cancellationToken);
    }

    public async Task<Stream?> OpenReadAsync(TenantContext tenant, string path, CancellationToken cancellationToken)
    {
        var blob = service.GetBlobContainerClient(TenantStorageNames.Container(tenant)).GetBlobClient(TenantStorageNames.BlobPath(path));
        try
        {
            return await blob.OpenReadAsync(cancellationToken: cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    public async Task DeleteAsync(TenantContext tenant, string path, CancellationToken cancellationToken)
    {
        var blob = service.GetBlobContainerClient(TenantStorageNames.Container(tenant)).GetBlobClient(TenantStorageNames.BlobPath(path));
        try
        {
            await blob.DeleteIfExistsAsync(cancellationToken: cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            // The tenant's container doesn't exist yet.
        }
    }
}

// Key Vault secrets named per tenant ("tenant-<id>--<name>"). The tenant part comes only from the
// TenantContext, so one tenant's code path can't read another's secret.
public sealed class KeyVaultTenantSecrets(SecretClient client) : ITenantSecrets
{
    public async Task<string?> GetAsync(TenantContext tenant, string name, CancellationToken cancellationToken)
    {
        var secretName = TenantStorageNames.Secret(tenant, name);
        try
        {
            var secret = await client.GetSecretAsync(secretName, version: null, cancellationToken);
            return secret.Value.Value;
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }
}

// An in-process cache whose keys always start with the tenant (TenantStorageNames.CacheKey).
public sealed class MemoryTenantCache(IMemoryCache cache) : ITenantCache
{
    public async Task<T> GetOrCreateAsync<T>(
        TenantContext tenant, string key, Func<CancellationToken, Task<T>> create, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var fullKey = TenantStorageNames.CacheKey(tenant, key);
        if (cache.TryGetValue(fullKey, out T? cached) && cached is not null)
        {
            return cached;
        }

        var value = await create(cancellationToken);
        cache.Set(fullKey, value, lifetime);
        return value;
    }

    public void Remove(TenantContext tenant, string key) => cache.Remove(TenantStorageNames.CacheKey(tenant, key));
}
