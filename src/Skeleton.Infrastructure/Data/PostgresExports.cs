using Microsoft.EntityFrameworkCore;
using Skeleton.Core.Conversation;
using Skeleton.Core.Exports;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// One day's export for one tenant (booking_exports). The file is at Path in the tenant's container.
public sealed class BookingExportRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    public Guid Id { get; set; }

    public DateOnly Day { get; set; }

    public string Path { get; set; } = "";

    public int Rows { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

// Exports in Postgres, read and written as the tenant, under the filter and row-level security.
public sealed class PostgresBookingExports(SkeletonDbContextFactory factory) : IBookingExports
{
    private const string RecordSql = $"""
        INSERT INTO booking_exports (tenant_id, id, day, path, rows, created_at)
        VALUES ({TenantCommands.Tenant}, @id, @day, @path, @rows, @now)
        ON CONFLICT (tenant_id, day) DO NOTHING
        """;

    public async Task<IReadOnlyList<ExportableBooking>> RequestedOnAsync(TenantContext tenant, DateOnly day, int max, CancellationToken cancellationToken)
    {
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);

        await using var db = factory.Create(tenant);

        // The global filter applies to FromSql too, on top of row-level security.
        var sessions = await db.Sessions
            .FromSql($"SELECT * FROM chat_sessions WHERE created_at >= {start} AND created_at < {end} AND state->>'phase' = {nameof(BookingPhase.Requested)}")
            .AsNoTracking()
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .Take(max)
            .Select(row => new { row.Id, row.CreatedAt, row.State })
            .ToListAsync(cancellationToken);

        var ids = sessions.Select(session => session.Id).ToList();
        var confirmed = await db.Confirmations.AsNoTracking()
            .Where(row => ids.Contains(row.SessionId))
            .ToDictionaryAsync(row => row.SessionId, row => row.DropOffDay, cancellationToken);

        return
        [
            .. sessions.Select(session => new ExportableBooking(
                session.Id,
                session.CreatedAt,
                BookingStateJson.Deserialize(session.State!).Values,
                confirmed.GetValueOrDefault(session.Id))),
        ];
    }

    public async Task<BookingExport?> FindByDayAsync(TenantContext tenant, DateOnly day, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var row = await db.Exports.AsNoTracking().SingleOrDefaultAsync(export => export.Day == day, cancellationToken);
        return row is null ? null : ToExport(row);
    }

    public async Task<BookingExport?> FindAsync(TenantContext tenant, Guid exportId, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var row = await db.Exports.AsNoTracking().SingleOrDefaultAsync(export => export.Id == exportId, cancellationToken);
        return row is null ? null : ToExport(row);
    }

    public async Task<BookingExport> RecordAsync(TenantContext tenant, DateOnly day, string path, int rows, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var db = factory.Create(tenant))
        {
            await using var command = await TenantCommands.CreateAsync(db, RecordSql, cancellationToken);
            command.With("id", Guid.NewGuid()).With("day", day).With("path", TenantStorageNames.BlobPath(path)).With("rows", rows).With("now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return await FindByDayAsync(tenant, day, cancellationToken)
            ?? throw new InvalidOperationException("The export was recorded but can't be read back as its tenant.");
    }

    internal static BookingExport ToExport(BookingExportRow row) => new(row.Id, row.Day, row.Path, row.Rows, row.CreatedAt);
}
