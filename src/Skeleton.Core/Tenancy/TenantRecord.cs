using System.Text.RegularExpressions;
using Skeleton.Core.Conversation;
using Skeleton.Core.Webhooks;

namespace Skeleton.Core.Tenancy;

// How a tenant's web chat is reached: its public widget key and the sites allowed to use it.
// The key is public (it's in the page), so the Origin allowlist is what ties it to the tenant.
public sealed partial class WebChatEntry
{
    public WebChatEntry(string publicKey, IEnumerable<string> allowedOrigins)
    {
        if (!PublicKeyPattern().IsMatch(publicKey))
        {
            throw new ArgumentException("A widget public key is 'pk_live_' or 'pk_test_' followed by 16 to 64 letters or digits.", nameof(publicKey));
        }

        var origins = new List<string>();
        foreach (var value in allowedOrigins)
        {
            if (!WebOrigin.TryNormalize(value, out var origin))
            {
                throw new ArgumentException($"'{value}' isn't a valid HTTPS origin.", nameof(allowedOrigins));
            }

            if (!origins.Contains(origin))
            {
                origins.Add(origin);
            }
        }

        if (origins.Count == 0)
        {
            throw new ArgumentException("Web chat needs at least one allowed origin.", nameof(allowedOrigins));
        }

        PublicKey = publicKey;
        AllowedOrigins = origins;
    }

    public string PublicKey { get; }

    // Normalized. Requests are checked against it through OriginPolicy.
    public IReadOnlyList<string> AllowedOrigins { get; }

    [GeneratedRegex("^pk_(live|test)_[A-Za-z0-9]{16,64}$")]
    private static partial Regex PublicKeyPattern();
}

// One tenant: who they are, how their web chat is reached and, if they connect a workshop
// system, its webhook endpoint. Stored as tenant data; tenant_entry_keys indexes the widget key
// and the webhook endpoint ID for entry.
public sealed class TenantRecord
{
    public TenantRecord(TenantId id, string displayName, WebChatEntry webChat, WebhookEntry? webhooks = null)
    {
        if (id.Value is null)
        {
            throw new ArgumentException("A tenant needs an ID.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 100)
        {
            throw new ArgumentException("A tenant needs a display name of at most 100 characters.", nameof(displayName));
        }

        Id = id;
        DisplayName = displayName.Trim();
        WebChat = webChat ?? throw new ArgumentNullException(nameof(webChat));
        Webhooks = webhooks;
    }

    public TenantId Id { get; }

    public string DisplayName { get; }

    public WebChatEntry WebChat { get; }

    public WebhookEntry? Webhooks { get; }
}

// Everything a conversation needs about its tenant: the record, the tenant's own wording, and its
// model token budget when its settings set one (otherwise the platform default applies).
public sealed record TenantProfile(TenantRecord Record, ReplyCatalog Replies, int? ModelTokensPerMinute = null);

// The current profile of one tenant, read as that tenant.
public interface ITenantProfiles
{
    Task<TenantProfile?> FindAsync(TenantContext tenant, CancellationToken cancellationToken);
}
