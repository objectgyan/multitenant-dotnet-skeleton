namespace Skeleton.Core.Tenancy;

// Tenant records and the entry lookups. The lookups are the only tenant data read before a
// TenantContext exists (tenant_entry_keys).
public interface ITenantDirectory
{
    ValueTask<TenantRecord?> FindByWidgetKeyAsync(string publicKey, CancellationToken cancellationToken);

    ValueTask<TenantRecord?> FindByWebhookEndpointAsync(string endpointId, CancellationToken cancellationToken);

    ValueTask<TenantRecord?> FindAsync(TenantId id, CancellationToken cancellationToken);
}

public sealed record ChatSession(Guid Id, TenantId TenantId, DateTimeOffset CreatedAt)
{
    // The longest a session lives, however often its token is refreshed, so a stolen token
    // can't be kept alive.
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);

    public bool HasExpired(DateTimeOffset now) => now - CreatedAt > MaxAge;
}

// Which origins web chat accepts on top of a tenant's allowlist. Plain HTTP on localhost, which
// WebOrigin allows for local widget work, counts only when AllowLoopback is set: the API sets
// it in Development and nowhere else, so a production tenant can't be reached from localhost
// even if its allowlist lists it.
public sealed record OriginPolicy(bool AllowLoopback)
{
    public static OriginPolicy Production { get; } = new(false);

    public static OriginPolicy Development { get; } = new(true);

    public bool Allows(WebChatEntry webChat, string? origin) =>
        WebOrigin.TryNormalize(origin, out var normalized)
        && (AllowLoopback || !WebOrigin.IsLoopback(normalized))
        && webChat.AllowedOrigins.Contains(normalized, StringComparer.Ordinal);
}

// Web chat sessions. Both calls are scoped to the given tenant: a session belonging to
// another tenant is never found.
public interface IChatSessionRegistry
{
    ValueTask<ChatSession> CreateAsync(TenantContext tenant, CancellationToken cancellationToken);

    ValueTask<ChatSession?> FindAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken);
}

public enum EntryRejection
{
    MissingKey,
    UnknownKey,
    MissingOrigin,
    OriginNotAllowed,
}

public sealed record TenantResolution(TenantRecord? Tenant, EntryRejection? Rejection)
{
    public static TenantResolution Resolved(TenantRecord tenant) => new(tenant, null);

    public static TenantResolution Rejected(EntryRejection rejection) => new(null, rejection);
}

// Resolves the tenant at entry, once, from what the platform controls. Fails closed: anything
// missing or unknown is rejected. Another channel adds its own Resolve method here, keyed on
// something the platform controls for that channel (a receiving mailbox, an Entra tenant ID).
public sealed class TenantResolver(ITenantDirectory directory, OriginPolicy policy)
{
    public TenantResolver(ITenantDirectory directory)
        : this(directory, OriginPolicy.Production)
    {
    }

    // Web chat: the widget key maps to one tenant, and the request's Origin must be on that
    // tenant's allowlist. A request without an Origin (not from a browser page) is rejected.
    public async Task<TenantResolution> ResolveWebChatAsync(string? publicKey, string? origin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(publicKey))
        {
            return TenantResolution.Rejected(EntryRejection.MissingKey);
        }

        if (string.IsNullOrWhiteSpace(origin))
        {
            return TenantResolution.Rejected(EntryRejection.MissingOrigin);
        }

        var tenant = await directory.FindByWidgetKeyAsync(publicKey.Trim(), cancellationToken).ConfigureAwait(false);
        if (tenant is null)
        {
            return TenantResolution.Rejected(EntryRejection.UnknownKey);
        }

        return policy.Allows(tenant.WebChat, origin)
            ? TenantResolution.Resolved(tenant)
            : TenantResolution.Rejected(EntryRejection.OriginNotAllowed);
    }
}
