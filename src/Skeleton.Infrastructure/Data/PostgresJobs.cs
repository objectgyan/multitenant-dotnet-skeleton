using Microsoft.EntityFrameworkCore;
using Skeleton.Core.Exports;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// Every tenant with a widget key: read from the entry lookup, the one table readable before a
// tenant is known, so listing tenants needs no rights a request doesn't have.
public sealed class PostgresTenantCatalog(SkeletonDbContextFactory factory) : ITenantCatalog
{
    public async Task<IReadOnlyList<TenantId>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = factory.CreateForEntry();
        var ids = await db.EntryKeys
            .Where(key => key.Kind == TenantEntryKeyRow.WidgetKey)
            .Select(key => key.TenantId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(cancellationToken);

        return [.. ids.Select(id => TenantId.TryParse(id, out var tenant) ? tenant : (TenantId?)null).OfType<TenantId>()];
    }
}

// The retention purge in Postgres, as the tenant: row-level security scopes every delete, and
// each statement also names the tenant itself, so two layers hold as everywhere else. No
// IgnoreQueryFilters, and no role with wider rights than the API's.
public sealed class PostgresTenantRetention(SkeletonDbContextFactory factory) : ITenantRetention
{
    private const string Tenant = TenantCommands.Tenant;

    // Each batch is a MATERIALIZED CTE, so it's chosen once and the limit holds (an IN (... LIMIT)
    // subquery may be run more than once).
    private const string KeysSql = $"""
        WITH batch AS MATERIALIZED (
            SELECT key FROM idempotency_keys WHERE tenant_id = {Tenant} AND created_at < @cutoff LIMIT @batch)
        DELETE FROM idempotency_keys AS k USING batch WHERE k.tenant_id = {Tenant} AND k.key = batch.key
        """;

    private const string EventsSql = $"""
        WITH batch AS MATERIALIZED (
            SELECT id FROM webhook_events WHERE tenant_id = {Tenant} AND status <> 'Pending' AND processed_at < @cutoff LIMIT @batch)
        DELETE FROM webhook_events AS e USING batch WHERE e.tenant_id = {Tenant} AND e.id = batch.id
        """;

    private const string ExportsSql = $"""
        WITH batch AS MATERIALIZED (
            SELECT id FROM booking_exports WHERE tenant_id = {Tenant} AND created_at < @cutoff LIMIT @batch)
        DELETE FROM booking_exports AS x USING batch WHERE x.tenant_id = {Tenant} AND x.id = batch.id
        RETURNING x.id, x.day, x.path, x.rows, x.created_at
        """;

    public async Task<PurgedRows> PurgeAsync(TenantContext tenant, RetentionCutoffs cutoffs, int batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cutoffs);
        await using var db = factory.Create(tenant);

        int keys;
        await using (var command = await TenantCommands.CreateAsync(db, KeysSql, cancellationToken))
        {
            keys = await command.With("cutoff", cutoffs.IdempotencyKeys).With("batch", batch).ExecuteNonQueryAsync(cancellationToken);
        }

        int events;
        await using (var command = await TenantCommands.CreateAsync(db, EventsSql, cancellationToken))
        {
            events = await command.With("cutoff", cutoffs.WebhookEvents).With("batch", batch).ExecuteNonQueryAsync(cancellationToken);
        }

        var exports = new List<BookingExport>();
        await using (var command = await TenantCommands.CreateAsync(db, ExportsSql, cancellationToken))
        {
            await using var reader = await command.With("cutoff", cutoffs.Exports).With("batch", batch).ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                exports.Add(new BookingExport(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1), reader.GetString(2), reader.GetInt32(3), reader.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        return new PurgedRows(keys, events, exports);
    }
}
