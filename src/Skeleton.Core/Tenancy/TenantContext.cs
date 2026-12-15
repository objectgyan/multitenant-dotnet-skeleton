using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Skeleton.Core.Tenancy;

// A tenant's ID, such as "shop-northside": 3 to 63 lowercase letters, digits and hyphens, so it
// is also valid inside a Blob container name, a Key Vault secret name and a Postgres setting.
public readonly partial record struct TenantId
{
    private TenantId(string value) => Value = value;

    public string Value { get; }

    public static TenantId Parse(string value) =>
        TryParse(value, out var id)
            ? id
            : throw new ArgumentException("A tenant ID is 3 to 63 lowercase letters, digits and hyphens, starting with a letter or digit.", nameof(value));

    public static bool TryParse([NotNullWhen(true)] string? value, out TenantId id)
    {
        id = value is not null && Pattern().IsMatch(value) ? new TenantId(value) : default;
        return id.Value is not null;
    }

    public override string ToString() => Value;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{2,62}$")]
    private static partial Regex Pattern();
}

// The tenant for one request. It's resolved once, at entry, from something the platform
// controls (here the widget key plus the Origin header; a mailbox or an Entra tenant ID work the
// same way). It never comes from a request body, query string, client header or model output.
// Immutable, and the host sets it once per request.
public sealed class TenantContext
{
    public TenantContext(TenantId tenantId)
    {
        if (tenantId.Value is null)
        {
            throw new ArgumentException("A tenant context needs a tenant ID.", nameof(tenantId));
        }

        TenantId = tenantId;
    }

    public TenantId TenantId { get; }
}
