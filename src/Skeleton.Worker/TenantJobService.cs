using System.Diagnostics;
using System.Diagnostics.Metrics;
using Skeleton.Core.Jobs;

namespace Skeleton.Worker;

// Runs one tenant job on its interval ("Jobs:<name>:Interval" overrides it), once per tenant each
// time (TenantJobRunner). Every replica may run it: the jobs claim work in the database, so two
// replicas never handle the same item.
public sealed partial class TenantJobService(ITenantJob job, TenantJobRunner runner, IConfiguration configuration, ILogger<TenantJobService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.GetValue($"Jobs:{job.Name}:Interval", job.Interval);
        using var timer = new PeriodicTimer(interval);
        Started(log, job.Name, interval);

        do
        {
            try
            {
                foreach (var run in await runner.RunAsync(job, stoppingToken))
                {
                    WorkerTelemetry.Record(job.Name, run);
                    if (run.Outcome != TenantJobOutcome.Completed)
                    {
                        TenantFailed(log, job.Name, run.Tenant.Value, run.Outcome, run.ErrorType ?? "(none)");
                    }
                    else if (run.Handled > 0)
                    {
                        TenantRan(log, job.Name, run.Tenant.Value, run.Handled, (long)run.Duration.TotalMilliseconds);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The tenant list couldn't be read (the database is down): try again next tick.
                // Only the type: a message could quote a query.
                RunFailed(log, job.Name, exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // IDs, counts and durations only: no message text, no values.
    [LoggerMessage(EventId = 7000, EventName = "TenantJobStarted", Level = LogLevel.Information,
        Message = "Job {Job}: running every {Interval}")]
    private static partial void Started(ILogger logger, string job, TimeSpan interval);

    [LoggerMessage(EventId = 7001, EventName = "TenantJobRan", Level = LogLevel.Information,
        Message = "Job {Job}: tenant {TenantId}, {Handled} handled in {DurationMs} ms")]
    private static partial void TenantRan(ILogger logger, string job, string tenantId, int handled, long durationMs);

    [LoggerMessage(EventId = 7002, EventName = "TenantJobFailed", Level = LogLevel.Error,
        Message = "Job {Job}: tenant {TenantId} {Outcome} ({ErrorType}); the other tenants ran")]
    private static partial void TenantFailed(ILogger logger, string job, string tenantId, TenantJobOutcome outcome, string errorType);

    [LoggerMessage(EventId = 7003, EventName = "TenantJobRunFailed", Level = LogLevel.Error,
        Message = "Job {Job}: run failed: {ErrorType}")]
    private static partial void RunFailed(ILogger logger, string job, string errorType);
}

// Job metrics, tagged with the job and the tenant, so one tenant's backlog or failures show up as
// that tenant's.
public static class WorkerTelemetry
{
    public const string SourceName = "Skeleton.Jobs";

    private static readonly Meter Meter = new(SourceName);
    private static readonly Counter<long> Items = Meter.CreateCounter<long>("skeleton.jobs.items", description: "Items a tenant job handled");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("skeleton.jobs.failures", description: "Tenant job runs that failed or timed out");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("skeleton.jobs.duration", unit: "ms", description: "One tenant's run of a job");

    public static void Record(string job, TenantJobRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var tags = new TagList { { "job", job }, { "tenant", run.Tenant.Value } };
        Duration.Record(run.Duration.TotalMilliseconds, tags);
        if (run.Outcome == TenantJobOutcome.Completed)
        {
            Items.Add(run.Handled, tags);
        }
        else
        {
            tags.Add("outcome", run.Outcome.ToString());
            Failures.Add(1, tags);
        }
    }
}
