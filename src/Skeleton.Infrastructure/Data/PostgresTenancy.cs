using Microsoft.EntityFrameworkCore;
using Npgsql;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// Tenants in Postgres. The entry lookups read tenant_entry_keys with no tenant; everything else
// is read as the found tenant, through the tenant filter and row-level security.
public sealed class PostgresTenantDirectory(SkeletonDbContextFactory factory) : ITenantDirectory, ITenantSettingsSource
{
    public ValueTask<TenantRecord?> FindByWidgetKeyAsync(string publicKey, CancellationToken cancellationToken) =>
        FindByEntryKeyAsync(TenantEntryKeyRow.WidgetKey, publicKey, cancellationToken);

    public ValueTask<TenantRecord?> FindByWebhookEndpointAsync(string endpointId, CancellationToken cancellationToken) =>
        FindByEntryKeyAsync(TenantEntryKeyRow.WebhookEndpoint, endpointId, cancellationToken);

    public async ValueTask<TenantRecord?> FindAsync(TenantId id, CancellationToken cancellationToken) =>
        (await LoadSettingsAsync(new TenantContext(id), cancellationToken))?.ToProfile().Record;

    // The tenant's current settings: the highest version. The document must name the tenant whose
    // row it is in, so a document written outside TenantSettingsStore can't impersonate another.
    public async Task<TenantSettingsDocument?> LoadSettingsAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var json = await db.Settings
            .OrderByDescending(row => row.Version)
            .Select(row => row.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        if (json is null)
        {
            return null;
        }

        var settings = TenantSettingsDocument.Parse(json);
        return settings.TenantId == tenant.TenantId.Value
            ? settings
            : throw new InvalidOperationException($"The stored settings for tenant '{tenant.TenantId}' name another tenant.");
    }

    private async ValueTask<TenantRecord?> FindByEntryKeyAsync(string kind, string value, CancellationToken cancellationToken)
    {
        string? tenantId;
        await using (var db = factory.CreateForEntry())
        {
            tenantId = await db.EntryKeys
                .Where(key => key.Kind == kind && key.Value == value)
                .Select(key => key.TenantId)
                .SingleOrDefaultAsync(cancellationToken);
        }

        return TenantId.TryParse(tenantId, out var id) ? await FindAsync(id, cancellationToken) : null;
    }
}

// Saves tenant settings. Every change is a new version; nothing is edited in place. The tenant's
// entry keys are replaced to match, in the same transaction.
public sealed class TenantSettingsStore(SkeletonDbContextFactory factory, TimeProvider time)
{
    private const string UniqueViolation = "23505";

    public async Task<int> SaveAsync(TenantContext tenant, TenantSettingsDocument settings, string changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.TenantId != tenant.TenantId.Value)
        {
            throw new ArgumentException("These settings are for another tenant.", nameof(settings));
        }

        // Everything is validated before anything is stored.
        var record = settings.ToProfile().Record;

        await using var db = factory.Create(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var version = (await db.Settings.MaxAsync(row => (int?)row.Version, cancellationToken) ?? 0) + 1;
        db.Settings.Add(new TenantSettingsRow { Version = version, Settings = settings.ToJson(), CreatedAt = time.GetUtcNow(), ChangedBy = changedBy });

        db.EntryKeys.RemoveRange(await db.EntryKeys.Where(key => key.TenantId == tenant.TenantId.Value).ToListAsync(cancellationToken));
        db.EntryKeys.Add(new TenantEntryKeyRow { Kind = TenantEntryKeyRow.WidgetKey, Value = record.WebChat.PublicKey });
        if (record.Webhooks is { } webhooks)
        {
            db.EntryKeys.Add(new TenantEntryKeyRow { Kind = TenantEntryKeyRow.WebhookEndpoint, Value = webhooks.EndpointId });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            // Entry keys are global by design (one key, one tenant), and only the platform's own
            // onboarding writes them, so naming the clash tells no tenant anything.
            throw new InvalidOperationException("The widget key or webhook endpoint in these settings already belongs to another tenant.", exception);
        }

        await transaction.CommitAsync(cancellationToken);
        return version;
    }

    // A new version only if these settings differ from the current ones: Development keeps its
    // seeded tenants up to date this way. Null when nothing changed.
    public async Task<int?> SaveIfChangedAsync(TenantContext tenant, TenantSettingsDocument settings, string changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using (var db = factory.Create(tenant))
        {
            var current = await db.Settings.AsNoTracking()
                .OrderByDescending(row => row.Version)
                .Select(row => row.Settings)
                .FirstOrDefaultAsync(cancellationToken);
            if (current is not null && TenantSettingsDocument.Parse(current).ToJson() == settings.ToJson())
            {
                return null;
            }
        }

        return await SaveAsync(tenant, settings, changedBy, cancellationToken);
    }
}

// Web chat sessions in Postgres, under the tenant filter and row-level security.
public sealed class PostgresChatSessionRegistry(SkeletonDbContextFactory factory, TimeProvider time) : IChatSessionRegistry
{
    public async ValueTask<ChatSession> CreateAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var row = new ChatSessionRow { Id = Guid.NewGuid(), CreatedAt = time.GetUtcNow() };
        db.Sessions.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return new ChatSession(row.Id, tenant.TenantId, row.CreatedAt);
    }

    public async ValueTask<ChatSession?> FindAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var row = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(session => session.Id == sessionId, cancellationToken);
        return row is null ? null : new ChatSession(row.Id, tenant.TenantId, row.CreatedAt);
    }
}
