using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Skeleton.Core.Webhooks;
using Skeleton.Infrastructure.Data;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite: a query without the row-level security tenant setting returns no rows and
// can't write. The tables come from the EF Core model, so a tenant table added later is covered
// without touching this suite, and one without forced RLS fails it.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class RowLevelSecurityTests(TenantDatabaseFixture db) : IAsyncLifetime
{
    private readonly TestApi _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> TenantOwnedTables => [.. Tables(typeof(ITenantOwned))];

    public static TheoryData<string> EntryLookupTables =>
        [.. Tables(typeof(ITenantStamped)).Except(Tables(typeof(ITenantOwned)))];

    // A row in every tenant table, written the way the app writes them.
    public async ValueTask InitializeAsync()
    {
        var session = await _api.StartAsync(TestApi.Northside);
        (await _api.SendAsync(session.SessionId, session.Token, "I'd like to book a repair")).Status.ShouldBe(HttpStatusCode.OK);

        // The scripted analyzer doesn't call the model, so the token budget gets its row directly: one
        // token, against no practical limit, since every test in this class writes one.
        await new PostgresTenantTokenBudget(db.Factory, TimeProvider.System).ReserveAsync(TenantDatabaseFixture.Northside, 1, int.MaxValue, Ct);

        // The async paths' tables, through their stores.
        var tenant = TenantDatabaseFixture.Northside;
        var booking = await _api.BookAsync(TestApi.Northside);
        var now = DateTimeOffset.UtcNow;
        await new PostgresWebhookInbox(db.Factory).EnqueueAsync(tenant, new WorkshopEvent("evt_" + Guid.NewGuid().ToString("N"), booking.SessionId, "friday"), now, Ct);
        (await new PostgresBookingConfirmations(db.WorkerFactory).ConfirmAsync(tenant, booking.SessionId, "friday", "evt_rls00001", now, Ct)).ShouldBe(ConfirmOutcome.Confirmed);
        await new PostgresBookingExports(db.WorkerFactory).RecordAsync(tenant, DateOnly.FromDateTime(now.UtcDateTime).AddDays(-400), "exports/rls.csv", 0, now, Ct);
        await new PostgresIdempotencyStore(db.Factory).ClaimAsync(tenant, "rls-" + Guid.NewGuid().ToString("N"), new byte[32], now, Ct);
    }

    public ValueTask DisposeAsync()
    {
        _api.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [MemberData(nameof(TenantOwnedTables))]
    public async Task Without_the_tenant_setting_a_tenant_table_returns_no_rows(string table)
    {
        (await db.CountAsOwnerAsync($"SELECT count(*) FROM {table}")).ShouldBeGreaterThan(0, $"{table} needs a row for this test to mean anything");

        foreach (var setting in new string?[] { null, "" })
        {
            (await CountAsAppAsync(table, setting)).ShouldBe(0, $"{table} returned rows with app.tenant_id = {setting ?? "(not set)"}");
        }

        (await CountAsAppAsync(table, TestApi.Northside.TenantId)).ShouldBeGreaterThan(0);
    }

    [Theory]
    [MemberData(nameof(TenantOwnedTables))]
    [MemberData(nameof(EntryLookupTables))]
    public async Task Every_tenant_table_has_forced_row_level_security(string table)
    {
        var (enabled, forced) = await db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand("SELECT relrowsecurity, relforcerowsecurity FROM pg_class WHERE relname = @table", connection);
            command.Parameters.AddWithValue("table", table);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            (await reader.ReadAsync(Ct)).ShouldBeTrue($"{table} doesn't exist");
            return (reader.GetBoolean(0), reader.GetBoolean(1));
        });

        enabled.ShouldBeTrue($"{table} has row-level security off");
        forced.ShouldBeTrue($"{table} doesn't force row-level security");
    }

    [Theory]
    [MemberData(nameof(TenantOwnedTables))]
    [MemberData(nameof(EntryLookupTables))]
    public async Task Without_the_tenant_setting_nothing_can_be_deleted_or_changed(string table)
    {
        var before = await db.CountAsOwnerAsync($"SELECT count(*) FROM {table}");

        var touched = await db.AsAppAsync(null, async connection =>
        {
            await using var delete = new NpgsqlCommand($"DELETE FROM {table}", connection);
            var deleted = await delete.ExecuteNonQueryAsync(Ct);
            await using var update = new NpgsqlCommand($"UPDATE {table} SET tenant_id = tenant_id", connection);
            return deleted + await update.ExecuteNonQueryAsync(Ct);
        });

        touched.ShouldBe(0);
        (await db.CountAsOwnerAsync($"SELECT count(*) FROM {table}")).ShouldBe(before);
    }

    [Fact]
    public async Task Without_the_tenant_setting_a_row_cant_be_inserted()
    {
        var error = await Should.ThrowAsync<PostgresException>(() => db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO chat_sessions (id, tenant_id, created_at, turn_count) VALUES (@id, 'shop-northside', now(), 0)", connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            return await command.ExecuteNonQueryAsync(Ct);
        }));

        error.SqlState.ShouldBe("42501");
    }

    private Task<long> CountAsAppAsync(string table, string? setting) => db.AsAppAsync(setting, async connection =>
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    });

    private static List<string> Tables(Type marker)
    {
        using var context = new DesignTimeSkeletonDbContextFactory().CreateDbContext([]);
        return [.. context.Model.GetEntityTypes()
            .Where(type => marker.IsAssignableFrom(type.ClrType))
            .Select(type => type.GetTableName()!)
            .Order(StringComparer.Ordinal)];
    }
}
