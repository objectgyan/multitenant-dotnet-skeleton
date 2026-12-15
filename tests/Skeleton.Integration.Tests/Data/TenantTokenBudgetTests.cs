using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Tenancy;

namespace Skeleton.Integration.Tests.Data;

// The token budget in Postgres, as the app role: reservations from many callers at once never
// overshoot the limit, settling adjusts the window the reservation was made in, old windows are
// purged, and one tenant's reservations never touch another's. Each test runs at a minute of its
// own, so they can't see each other's windows.
[Collection(TenantDatabaseCollection.Name)]
public sealed class TenantTokenBudgetTests(TenantDatabaseFixture db)
{
    private static readonly TenantContext Northside = TenantDatabaseFixture.Northside;
    private static readonly TenantContext Harbour = TenantDatabaseFixture.Harbour;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_reservations_never_overshoot_the_limit()
    {
        var budget = Budget(Minute(1), out _);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            try
            {
                await budget.ReserveAsync(Northside, 1_000, 10_000, Ct);
                return true;
            }
            catch (TenantBudgetExceededException)
            {
                return false;
            }
        }));

        attempts.Count(reserved => reserved).ShouldBe(10);
        (await TokensAsync(Northside, Minute(1))).ShouldBe(10_000);
    }

    [Fact]
    public async Task Settling_adjusts_the_window_the_reservation_was_made_in()
    {
        var budget = Budget(Minute(2), out var clock);
        var reservation = await budget.ReserveAsync(Northside, 3_000, 10_000, Ct);
        clock.Advance(TimeSpan.FromMinutes(1));

        await budget.SettleAsync(Northside, reservation, 1_200);

        (await TokensAsync(Northside, Minute(2))).ShouldBe(1_200);
        (await TokensAsync(Northside, Minute(2).AddMinutes(1))).ShouldBe(0);
    }

    [Fact]
    public async Task Releasing_gives_the_whole_reservation_back()
    {
        var budget = Budget(Minute(3), out _);
        var kept = await budget.ReserveAsync(Northside, 2_000, 10_000, Ct);
        var released = await budget.ReserveAsync(Northside, 3_000, 10_000, Ct);

        await budget.ReleaseAsync(Northside, released);

        (await TokensAsync(Northside, Minute(3))).ShouldBe(kept.Tokens);
    }

    [Fact]
    public async Task The_previous_minute_still_counts_early_in_the_next()
    {
        var budget = Budget(Minute(4).AddSeconds(50), out var clock);
        await budget.ReserveAsync(Northside, 8_000, 10_000, Ct);
        clock.Advance(TimeSpan.FromSeconds(16));

        // 6 seconds into the next minute, 90% of the 8,000 still counts.
        await Should.ThrowAsync<TenantBudgetExceededException>(() => budget.ReserveAsync(Northside, 3_000, 10_000, Ct));
        await budget.ReserveAsync(Northside, 2_800, 10_000, Ct);
    }

    [Fact]
    public async Task Windows_older_than_an_hour_are_purged_as_the_tenant_reserves()
    {
        var budget = Budget(Minute(5), out var clock);
        await budget.ReserveAsync(Northside, 1_000, 10_000, Ct);
        clock.Advance(PostgresTenantTokenBudget.Kept + TimeSpan.FromMinutes(2));

        await budget.ReserveAsync(Northside, 1_000, 10_000, Ct);

        (await db.CountAsOwnerAsync("SELECT count(*) FROM tenant_token_windows WHERE window_start = @window", ("window", Minute(5)))).ShouldBe(0);
    }

    [Fact]
    public async Task One_tenants_reservations_never_touch_anothers()
    {
        var budget = Budget(Minute(6), out _);
        await budget.ReserveAsync(Northside, 10_000, 10_000, Ct);

        await Should.ThrowAsync<TenantBudgetExceededException>(() => budget.ReserveAsync(Northside, 1, 10_000, Ct));
        await budget.ReserveAsync(Harbour, 10_000, 10_000, Ct);

        (await TokensAsync(Northside, Minute(6))).ShouldBe(10_000);
        (await TokensAsync(Harbour, Minute(6))).ShouldBe(10_000);
    }

    [Fact]
    public async Task An_unreachable_database_refuses_the_reservation()
    {
        await using var unreachable = new SkeletonDbContextFactory("Host=127.0.0.1;Port=1;Database=skeleton;Username=skeleton_app;Password=none;Timeout=2");
        var budget = new PostgresTenantTokenBudget(unreachable, new TestClock(Minute(7)));

        var refused = await Should.ThrowAsync<TenantBudgetUnavailableException>(() => budget.ReserveAsync(Northside, 1_000, 10_000, Ct));

        refused.InnerException.ShouldBeNull();
    }

    private ITenantTokenBudget Budget(DateTimeOffset start, out TestClock clock)
    {
        clock = new TestClock(start);
        return new PostgresTenantTokenBudget(db.Factory, clock);
    }

    // What's really stored for the tenant in that window, read as the database owner.
    private Task<long> TokensAsync(TenantContext tenant, DateTimeOffset window) => db.CountAsOwnerAsync(
        "SELECT COALESCE(sum(tokens), 0)::bigint FROM tenant_token_windows WHERE tenant_id = @tenant AND window_start = @window",
        ("tenant", tenant.TenantId.Value),
        ("window", SlidingTokenWindow.StartOf(window)));

    // The start of a minute of its own, in a year no other test uses.
    private static DateTimeOffset Minute(int test) => new DateTimeOffset(2032, 6, 1, 9, 0, 0, TimeSpan.Zero).AddHours(test * 3);
}

// A tenant's own budget in its settings: validated when the settings are loaded, like the rest.
public sealed class TenantSettingsBudgetTests
{
    [Fact]
    public void A_budget_in_range_reaches_the_profile_and_survives_a_round_trip()
    {
        var settings = DevelopmentTenants.Northside;
        settings.ModelBudget = new TenantSettingsDocument.ModelBudgetSettings { TokensPerMinute = 20_000 };

        settings.ToProfile().ModelTokensPerMinute.ShouldBe(20_000);
        TenantSettingsDocument.Parse(settings.ToJson()).ToProfile().ModelTokensPerMinute.ShouldBe(20_000);
        settings.ToJson().ShouldContain("\"modelBudget\":{\"tokensPerMinute\":20000}");
    }

    [Fact]
    public void Without_a_budget_the_platform_default_applies() =>
        DevelopmentTenants.Northside.ToProfile().ModelTokensPerMinute.ShouldBeNull();

    [Theory]
    [InlineData(0)]
    [InlineData(4_999)]
    [InlineData(1_000_001)]
    public void A_budget_out_of_range_is_refused(int tokensPerMinute)
    {
        var settings = DevelopmentTenants.Northside;
        settings.ModelBudget = new TenantSettingsDocument.ModelBudgetSettings { TokensPerMinute = tokensPerMinute };

        Should.Throw<ArgumentException>(settings.ToProfile).Message.ShouldContain("modelBudget.tokensPerMinute");
    }
}
