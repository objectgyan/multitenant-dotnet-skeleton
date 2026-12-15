namespace Skeleton.Core.Tenancy;

// A tenant's model token budget: tokens per minute, shared by every API replica. A model call
// reserves its worst case first and settles to what it actually used after, so one tenant can't
// spend the shared deployment's capacity out from under the others (README checkpoint 11). The
// tenant is always the TenantContext, never a value from the request; the limit comes from the
// tenant's settings.
public interface ITenantTokenBudget
{
    // Adds the tokens to the tenant's current window if the sliding minute stays within the limit,
    // atomically across replicas. Throws TenantBudgetExceededException when it wouldn't, and
    // TenantBudgetUnavailableException when the budget can't be checked (fail closed).
    Task<TokenReservation> ReserveAsync(TenantContext tenant, int tokens, int limit, CancellationToken cancellationToken);

    // Replaces a reservation with what the call actually used, refunding the difference (or
    // charging it, if the estimate was low). Not cancellable, so a cancelled request still refunds.
    Task SettleAsync(TenantContext tenant, TokenReservation reservation, long actualTokens);

    // A call that failed or was cancelled gives its whole reservation back.
    Task ReleaseAsync(TenantContext tenant, TokenReservation reservation) => SettleAsync(tenant, reservation, 0);
}

// Tokens reserved in one window. Settling adjusts that window, even if a new one has started.
public sealed record TokenReservation(DateTimeOffset WindowStart, int Tokens);

public static class TokenBudgetLimits
{
    // The smallest budget allowed: it has to fit one turn's worst-case reservation (the prompt
    // estimate plus the output cap), or every call would be refused.
    public const int MinTokensPerMinute = 5_000;

    public const int MaxTokensPerMinute = 1_000_000;

    public static bool IsValid(int tokensPerMinute) => tokensPerMinute is >= MinTokensPerMinute and <= MaxTokensPerMinute;
}

// The sliding-minute arithmetic both stores share. Tokens are counted in fixed one-minute
// windows, and a call is allowed while the previous window's tokens, weighted by how much of it
// the last 60 seconds still cover, plus the current window's, plus the new reservation, stay
// within the limit. A plain fixed window would let a tenant spend nearly twice its budget across
// a window boundary; this approximation closes that with no extra state.
public static class SlidingTokenWindow
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(1);

    public static DateTimeOffset StartOf(DateTimeOffset now) =>
        new(now.UtcTicks - (now.UtcTicks % Length.Ticks), TimeSpan.Zero);

    // The share of the previous window the sliding minute still covers: 1 at the start of the
    // current window, falling to 0 at its end.
    public static double CarryFactor(DateTimeOffset now) => 1 - ((now - StartOf(now)) / Length);

    public static long Carried(long previousTokens, DateTimeOffset now) => (long)Math.Ceiling(previousTokens * CarryFactor(now));

    public static bool Allows(long previousTokens, long currentTokens, int tokens, int limit, DateTimeOffset now) =>
        tokens <= limit && Carried(previousTokens, now) + currentTokens + tokens <= limit;

    // Until the current window ends, by which time the previous one no longer counts at all.
    public static TimeSpan RetryAfter(DateTimeOffset now) =>
        TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling((StartOf(now) + Length - now).TotalSeconds), 1, Length.TotalSeconds));
}

// A model call refused for capacity. Never swallowed as an unclear turn, and content-free: no
// prompt, no tokens and no inner exception, which could quote either.
public abstract class TenantCapacityException(string message) : Exception(message);

public sealed class TenantBudgetExceededException(TimeSpan retryAfter)
    : TenantCapacityException("The tenant's model token budget for this minute is used up.")
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

// Fail closed: when the shared budget can't be read, the model isn't called at all, rather than
// allowing unlimited use while the store is down.
public sealed class TenantBudgetUnavailableException()
    : TenantCapacityException("The tenant's model token budget couldn't be checked, so the model wasn't called.");

// One process only, so for unit tests and local tools such as the live evals. The API uses the
// Postgres budget, which every replica shares; this one would allow each replica its own budget.
public sealed class InMemoryTenantTokenBudget(TimeProvider clock) : ITenantTokenBudget
{
    private readonly Dictionary<(TenantId Tenant, DateTimeOffset Window), long> _windows = [];

    public Task<TokenReservation> ReserveAsync(TenantContext tenant, int tokens, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokens);
        cancellationToken.ThrowIfCancellationRequested();

        var now = clock.GetUtcNow();
        var window = SlidingTokenWindow.StartOf(now);
        lock (_windows)
        {
            var current = _windows.GetValueOrDefault((tenant.TenantId, window));
            var previous = _windows.GetValueOrDefault((tenant.TenantId, window - SlidingTokenWindow.Length));
            if (!SlidingTokenWindow.Allows(previous, current, tokens, limit, now))
            {
                throw new TenantBudgetExceededException(SlidingTokenWindow.RetryAfter(now));
            }

            _windows[(tenant.TenantId, window)] = current + tokens;
        }

        return Task.FromResult(new TokenReservation(window, tokens));
    }

    public Task SettleAsync(TenantContext tenant, TokenReservation reservation, long actualTokens)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(reservation);

        lock (_windows)
        {
            var key = (tenant.TenantId, reservation.WindowStart);
            _windows[key] = Math.Max(0, _windows.GetValueOrDefault(key) + (Math.Max(0, actualTokens) - reservation.Tokens));
        }

        return Task.CompletedTask;
    }

    // The tokens counted in the tenant's window that contains the given time, for tests.
    public long Used(TenantContext tenant, DateTimeOffset at)
    {
        lock (_windows)
        {
            return _windows.GetValueOrDefault((tenant.TenantId, SlidingTokenWindow.StartOf(at)));
        }
    }
}
