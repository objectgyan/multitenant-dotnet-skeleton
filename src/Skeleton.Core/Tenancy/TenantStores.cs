using System.Text.RegularExpressions;

namespace Skeleton.Core.Tenancy;

// Files for one tenant (Blob storage). Each tenant has its own container, named from the
// TenantContext; callers give only a path inside it.
public interface ITenantFileStore
{
    Task WriteAsync(TenantContext tenant, string path, Stream content, CancellationToken cancellationToken);

    // Null when the file doesn't exist in this tenant's container.
    Task<Stream?> OpenReadAsync(TenantContext tenant, string path, CancellationToken cancellationToken);

    // Nothing happens when the file doesn't exist.
    Task DeleteAsync(TenantContext tenant, string path, CancellationToken cancellationToken);
}

// Secrets for one tenant (Key Vault), such as the key for a system that tenant connects. The
// secret name is built from the TenantContext, so one tenant can never ask for another's.
public interface ITenantSecrets
{
    Task<string?> GetAsync(TenantContext tenant, string name, CancellationToken cancellationToken);
}

// A cache whose keys always include the tenant.
public interface ITenantCache
{
    Task<T> GetOrCreateAsync<T>(TenantContext tenant, string key, Func<CancellationToken, Task<T>> create, TimeSpan lifetime, CancellationToken cancellationToken);

    void Remove(TenantContext tenant, string key);
}

// How tenant-scoped names are built. Adapters use these and nothing else, so names can't be
// assembled from request data.
public static partial class TenantStorageNames
{
    // "tenant-shop-northside": a valid Blob container name (3-63 lowercase letters, digits, hyphens).
    public static string Container(TenantContext tenant) => "tenant-" + tenant.TenantId.Value;

    // A path inside the tenant's container: segments of letters, digits, '.', '_' and '-', with
    // no empty, '.' or '..' segments and no leading or trailing slash. Anything else is refused,
    // so a path can't climb out of the container or name another one.
    public static string BlobPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var segments = path.Split('/');
        if (path.Length is 0 or > 1_024 || segments.Any(segment => segment is "" or "." or ".." || !PathSegment().IsMatch(segment)))
        {
            throw new ArgumentException("A file path is slash-separated segments of letters, digits, '.', '_' and '-'.", nameof(path));
        }

        return path;
    }

    // "tenant-shop-northside--booking-api-key". Key Vault names allow letters, digits and
    // hyphens; the secret's own name can't contain "--", so the tenant part is unambiguous.
    public static string Secret(TenantContext tenant, string name)
    {
        if (!SecretName().IsMatch(name))
        {
            throw new ArgumentException("A secret name is lowercase letters and digits, separated by single hyphens.", nameof(name));
        }

        var full = $"tenant-{tenant.TenantId.Value}--{name}";
        return full.Length <= 127 ? full : throw new ArgumentException("The secret name is too long.", nameof(name));
    }

    public static string CacheKey(TenantContext tenant, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return $"tenant:{tenant.TenantId.Value}:{key}";
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,255}$")]
    private static partial Regex PathSegment();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SecretName();
}
