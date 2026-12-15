using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// Tokens one tenant's model calls used in one minute (tenant_token_windows).
public sealed class TokenWindowRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    // The start of the minute, UTC.
    public DateTimeOffset WindowStart { get; set; }

    public int Tokens { get; set; }
}

// The tenant token budget every API replica shares, in Postgres: one row per tenant per minute.
// A reservation is one atomic statement, an upsert whose condition is the sliding-minute check
// (SlidingTokenWindow), so concurrent calls from any number of replicas can't overshoot the
// limit. The tenant is never a parameter: the statement reads it from app.tenant_id, which the
// connection interceptor sets from the TenantContext, and row-level security holds it there.
//
// Fail closed: if the database can't be reached the reservation throws
// TenantBudgetUnavailableException and the model isn't called, rather than allowing unlimited
// use while the budget can't be counted.
public sealed class PostgresTenantTokenBudget(SkeletonDbContextFactory factory, TimeProvider time) : ITenantTokenBudget
{
    // Windows older than this are deleted as the tenant makes new reservations.
    public static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    private const string Tenant = $"current_setting('{SkeletonDbContext.TenantSetting}', true)";

    // The previous window is read once; the insert and the conflict update both check the sliding
    // minute against it. On a conflict the row is locked, so the check and the add are one step.
    private const string ReserveSql = $"""
        WITH purged AS (
            DELETE FROM tenant_token_windows WHERE tenant_id = {Tenant} AND window_start < @oldest
        ),
        previous AS (
            SELECT COALESCE((SELECT tokens FROM tenant_token_windows WHERE tenant_id = {Tenant} AND window_start = @previous), 0) AS tokens
        )
        INSERT INTO tenant_token_windows AS w (tenant_id, window_start, tokens)
        SELECT {Tenant}, @window, @tokens FROM previous
        WHERE ceil(previous.tokens * @carry) + @tokens <= @limit
        ON CONFLICT (tenant_id, window_start) DO UPDATE
            SET tokens = w.tokens + EXCLUDED.tokens
            WHERE ceil((SELECT tokens FROM previous) * @carry) + w.tokens + EXCLUDED.tokens <= @limit
        RETURNING w.tokens
        """;

    private const string SettleSql = $"""
        UPDATE tenant_token_windows SET tokens = GREATEST(tokens + @delta, 0)
        WHERE tenant_id = {Tenant} AND window_start = @window
        """;

    public async Task<TokenReservation> ReserveAsync(TenantContext tenant, int tokens, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokens);

        var now = time.GetUtcNow();
        var window = SlidingTokenWindow.StartOf(now);
        if (tokens > limit)
        {
            throw new TenantBudgetExceededException(SlidingTokenWindow.RetryAfter(now));
        }

        object? reserved;
        try
        {
            await using var db = factory.Create(tenant);
            await using var command = await CommandAsync(db, ReserveSql, cancellationToken);
            Add(command, "oldest", window - Kept);
            Add(command, "previous", window - SlidingTokenWindow.Length);
            Add(command, "window", window);
            Add(command, "tokens", tokens);
            Add(command, "limit", limit);
            Add(command, "carry", SlidingTokenWindow.CarryFactor(now));
            reserved = await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever went wrong, the budget wasn't counted, so the call doesn't happen. Nothing
            // from the original error is kept: it could quote the statement.
            throw new TenantBudgetUnavailableException();
        }

        return reserved is null
            ? throw new TenantBudgetExceededException(SlidingTokenWindow.RetryAfter(now))
            : new TokenReservation(window, tokens);
    }

    public async Task SettleAsync(TenantContext tenant, TokenReservation reservation, long actualTokens)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(reservation);

        var delta = Math.Clamp(Math.Max(0, actualTokens) - reservation.Tokens, int.MinValue, int.MaxValue);
        if (delta == 0)
        {
            return;
        }

        await using var db = factory.Create(tenant);
        await using var command = await CommandAsync(db, SettleSql, CancellationToken.None);
        Add(command, "delta", (int)delta);
        Add(command, "window", reservation.WindowStart);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    // Opening the context's connection runs the tenant interceptor, which sets app.tenant_id.
    private static async Task<DbCommand> CommandAsync(SkeletonDbContext db, string sql, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static void Add(DbCommand command, string name, object value) => command.Parameters.Add(new NpgsqlParameter(name, value));
}
