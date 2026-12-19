using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Tests.Jobs;

public sealed class TenantJobRunnerTests
{
    private static readonly TenantId[] Tenants = [TenantId.Parse("shop-a1"), TenantId.Parse("shop-b2"), TenantId.Parse("shop-c3")];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_tenant_runs_once_under_its_own_context()
    {
        var job = new RecordingJob();
        var runs = await Runner().RunAsync(job, Ct);

        job.Seen.Select(context => context.TenantId).ShouldBe(Tenants, ignoreOrder: true);
        job.Seen.Distinct().Count().ShouldBe(Tenants.Length, "each tenant gets a context of its own");
        runs.ShouldAllBe(run => run.Outcome == TenantJobOutcome.Completed && run.Handled == 1);
    }

    [Fact]
    public async Task A_tenant_that_fails_is_recorded_and_the_others_still_run()
    {
        var job = new RecordingJob { FailFor = Tenants[0] };
        var runs = await Runner().RunAsync(job, Ct);

        runs.Single(run => run.Tenant == Tenants[0]).ShouldSatisfyAllConditions(
            run => run.Outcome.ShouldBe(TenantJobOutcome.Failed),
            run => run.ErrorType.ShouldBe(nameof(InvalidOperationException)));
        runs.Where(run => run.Tenant != Tenants[0]).ShouldAllBe(run => run.Outcome == TenantJobOutcome.Completed);
    }

    [Fact]
    public async Task A_tenant_past_its_time_limit_is_stopped_and_the_others_still_run()
    {
        var job = new RecordingJob { HangFor = Tenants[1] };
        var runs = await new TenantJobRunner(new Catalog(), TimeProvider.System, TimeSpan.FromMilliseconds(200)).RunAsync(job, Ct);

        runs.Single(run => run.Tenant == Tenants[1]).Outcome.ShouldBe(TenantJobOutcome.TimedOut);
        runs.Count(run => run.Outcome == TenantJobOutcome.Completed).ShouldBe(2);
    }

    [Fact]
    public async Task The_first_tenant_rotates_between_runs()
    {
        var runner = Runner();
        var firsts = new List<TenantId>();
        for (var run = 0; run < Tenants.Length; run++)
        {
            firsts.Add((await runner.RunAsync(new RecordingJob(), Ct))[0].Tenant);
        }

        firsts.ShouldBe(Tenants, ignoreOrder: true);
    }

    [Fact]
    public async Task Stopping_the_worker_stops_the_run()
    {
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => Runner().RunAsync(new RecordingJob(), stop.Token));
    }

    private static TenantJobRunner Runner() => new(new Catalog(), TimeProvider.System);

    private sealed class Catalog : ITenantCatalog
    {
        public Task<IReadOnlyList<TenantId>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TenantId>>(Tenants);
    }

    private sealed class RecordingJob : ITenantJob
    {
        public List<TenantContext> Seen { get; } = [];

        public TenantId? FailFor { get; init; }

        public TenantId? HangFor { get; init; }

        public string Name => "recording";

        public TimeSpan Interval => TimeSpan.FromMinutes(1);

        public async Task<int> RunAsync(TenantContext tenant, CancellationToken cancellationToken)
        {
            Seen.Add(tenant);
            if (tenant.TenantId == FailFor)
            {
                throw new InvalidOperationException("Synthetic failure.");
            }

            if (tenant.TenantId == HangFor)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return 1;
        }
    }
}
