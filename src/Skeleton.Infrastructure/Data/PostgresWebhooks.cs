using Microsoft.EntityFrameworkCore;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;

namespace Skeleton.Infrastructure.Data;

// One accepted workshop event (webhook_events): only the fields the job applies, never the raw body.
public sealed class WebhookEventRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    public Guid Id { get; set; }

    public string EventId { get; set; } = "";

    public Guid BookingId { get; set; }

    public string DropOffDay { get; set; } = "";

    public string Status { get; set; } = "";

    public DateTimeOffset ReceivedAt { get; set; }

    public DateTimeOffset? ClaimedUntil { get; set; }

    public DateTimeOffset? ProcessedAt { get; set; }
}

// The drop-off day the shop confirmed for a booking (booking_confirmations).
public sealed class BookingConfirmationRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    public Guid SessionId { get; set; }

    public string DropOffDay { get; set; } = "";

    public string EventId { get; set; } = "";

    public DateTimeOffset ConfirmedAt { get; set; }
}

// The webhook inbox in Postgres. Every statement is scoped to app.tenant_id, so a tenant can only
// queue, claim and mark its own events, and the pending limit counts only its own queue.
public sealed class PostgresWebhookInbox(SkeletonDbContextFactory factory) : IWebhookInbox
{
    private const string Tenant = TenantCommands.Tenant;

    // The count and the insert are one statement. Concurrent calls can each see room for one more,
    // so the limit is approximate by at most the number of concurrent requests, which is enough to
    // keep one tenant's queue bounded.
    private const string EnqueueSql = $"""
        WITH pending AS (
            SELECT count(*) AS n FROM webhook_events WHERE tenant_id = {Tenant} AND status = 'Pending'
        )
        INSERT INTO webhook_events (tenant_id, id, event_id, booking_id, drop_off_day, status, received_at)
        SELECT {Tenant}, @id, @event, @booking, @day, 'Pending', @now FROM pending WHERE pending.n < @max
        ON CONFLICT (tenant_id, event_id) DO NOTHING
        RETURNING 1
        """;

    private const string ExistsSql = $"SELECT 1 FROM webhook_events WHERE tenant_id = {Tenant} AND event_id = @event";

    // SKIP LOCKED: two workers on one tenant take different events, and neither waits. The batch is
    // a MATERIALIZED CTE: as an IN (... LIMIT) subquery Postgres may run it more than once and
    // claim more than the batch, which would let one tenant's backlog run long.
    private const string ClaimSql = $"""
        WITH batch AS MATERIALIZED (
            SELECT id FROM webhook_events
            WHERE tenant_id = {Tenant} AND status = 'Pending' AND (claimed_until IS NULL OR claimed_until < @now)
            ORDER BY received_at, id
            LIMIT @batch
            FOR UPDATE SKIP LOCKED
        )
        UPDATE webhook_events AS e SET claimed_until = @until
        FROM batch
        WHERE e.tenant_id = {Tenant} AND e.id = batch.id
        RETURNING e.id, e.event_id, e.booking_id, e.drop_off_day, e.received_at
        """;

    private const string MarkSql = $"""
        UPDATE webhook_events SET status = @status, processed_at = @now, claimed_until = NULL
        WHERE tenant_id = {Tenant} AND id = @id
        """;

    public async Task<WebhookEnqueueOutcome> EnqueueAsync(TenantContext tenant, WorkshopEvent workshopEvent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workshopEvent);
        await using var db = factory.Create(tenant);
        await using (var insert = await TenantCommands.CreateAsync(db, EnqueueSql, cancellationToken))
        {
            insert.With("id", Guid.NewGuid()).With("event", workshopEvent.EventId).With("booking", workshopEvent.BookingId)
                .With("day", workshopEvent.DropOffDay).With("now", now).With("max", (long)WebhookLimits.MaxPending);
            if (await insert.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return WebhookEnqueueOutcome.Accepted;
            }
        }

        await using var exists = await TenantCommands.CreateAsync(db, ExistsSql, cancellationToken);
        exists.With("event", workshopEvent.EventId);
        return await exists.ExecuteScalarAsync(cancellationToken) is not null ? WebhookEnqueueOutcome.Duplicate : WebhookEnqueueOutcome.Full;
    }

    public async Task<IReadOnlyList<QueuedWebhookEvent>> ClaimAsync(TenantContext tenant, int batch, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batch);
        await using var db = factory.Create(tenant);
        await using var command = await TenantCommands.CreateAsync(db, ClaimSql, cancellationToken);
        command.With("until", now + lease).With("now", now).With("batch", batch);

        var claimed = new List<(DateTimeOffset ReceivedAt, QueuedWebhookEvent Event)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            claimed.Add((reader.GetFieldValue<DateTimeOffset>(4), new QueuedWebhookEvent(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3))));
        }

        return [.. claimed.OrderBy(entry => entry.ReceivedAt).ThenBy(entry => entry.Event.Id).Select(entry => entry.Event)];
    }

    public async Task MarkAsync(TenantContext tenant, Guid id, WebhookEventStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        await using var command = await TenantCommands.CreateAsync(db, MarkSql, cancellationToken);
        command.With("status", status.ToString()).With("now", now).With("id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

// Confirmations in Postgres. The booking is looked up as the tenant first; the foreign key then
// holds the same line in the database: it's on (tenant_id, session_id), because Postgres checks
// foreign keys without row-level security, so a key on session_id alone would accept another
// tenant's session.
public sealed class PostgresBookingConfirmations(SkeletonDbContextFactory factory) : IBookingConfirmations
{
    private const string UpsertSql = $"""
        INSERT INTO booking_confirmations (tenant_id, session_id, drop_off_day, event_id, confirmed_at)
        VALUES ({TenantCommands.Tenant}, @session, @day, @event, @now)
        ON CONFLICT (tenant_id, session_id) DO UPDATE
            SET drop_off_day = EXCLUDED.drop_off_day, event_id = EXCLUDED.event_id, confirmed_at = EXCLUDED.confirmed_at
        """;

    public async Task<ConfirmOutcome> ConfirmAsync(TenantContext tenant, Guid bookingId, string dropOffDay, string eventId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var session = await db.Sessions.AsNoTracking()
            .Where(row => row.Id == bookingId)
            .Select(row => new { row.State })
            .SingleOrDefaultAsync(cancellationToken);

        if (session is null)
        {
            return ConfirmOutcome.UnknownBooking;
        }

        if (session.State is null || BookingStateJson.Deserialize(session.State).Phase != BookingPhase.Requested)
        {
            return ConfirmOutcome.NotRequested;
        }

        await using var command = await TenantCommands.CreateAsync(db, UpsertSql, cancellationToken);
        command.With("session", bookingId).With("day", dropOffDay).With("event", eventId).With("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return ConfirmOutcome.Confirmed;
    }
}
