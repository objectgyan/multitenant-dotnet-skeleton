using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Jobs;

// Every tenant, for jobs that run per tenant. Only the IDs: each tenant's data is then read as
// that tenant, through the same filter and row-level security as a request.
public interface ITenantCatalog
{
    Task<IReadOnlyList<TenantId>> ListAsync(CancellationToken cancellationToken);
}

// Work done in the background for one tenant at a time (README checkpoint 12). A job gets the
// TenantContext for the tenant it's running as and nothing else: it can't list, choose or switch
// tenants, and whatever it reads (a queued event, a stored row) can't change which tenant it is.
// Each run handles a bounded amount of work, so one tenant's backlog waits for the next run
// instead of holding up every other tenant.
public interface ITenantJob
{
    // Short and stable, for logs and metrics: "webhook-events", "booking-exports".
    string Name { get; }

    // How often the worker runs it.
    TimeSpan Interval { get; }

    // The number of items handled, for logs and metrics.
    Task<int> RunAsync(TenantContext tenant, CancellationToken cancellationToken);
}

public enum TenantJobOutcome
{
    Completed,
    Failed,
    TimedOut,
}

public sealed record TenantJobRun(TenantId Tenant, TenantJobOutcome Outcome, int Handled, TimeSpan Duration, string? ErrorType = null);

// Runs a job once for every tenant, each under its own TenantContext. A tenant that fails or runs
// past its time limit is recorded and skipped; the others still run. The starting tenant rotates
// from one run to the next, so a slow tenant early in the list can't always delay the rest.
public sealed class TenantJobRunner(ITenantCatalog catalog, TimeProvider time, TimeSpan perTenantLimit)
{
    public static readonly TimeSpan DefaultPerTenantLimit = TimeSpan.FromSeconds(30);

    private int _offset;

    public TenantJobRunner(ITenantCatalog catalog, TimeProvider time)
        : this(catalog, time, DefaultPerTenantLimit)
    {
    }

    public async Task<IReadOnlyList<TenantJobRun>> RunAsync(ITenantJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        var tenants = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var runs = new List<TenantJobRun>(tenants.Count);
        if (tenants.Count == 0)
        {
            return runs;
        }

        var start = (int)((uint)Interlocked.Increment(ref _offset) % (uint)tenants.Count);
        for (var index = 0; index < tenants.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runs.Add(await RunTenantAsync(job, tenants[(start + index) % tenants.Count], cancellationToken).ConfigureAwait(false));
        }

        return runs;
    }

    private async Task<TenantJobRun> RunTenantAsync(ITenantJob job, TenantId tenant, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(perTenantLimit);

        try
        {
            var handled = await job.RunAsync(new TenantContext(tenant), limit.Token).ConfigureAwait(false);
            return new TenantJobRun(tenant, TenantJobOutcome.Completed, handled, time.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TenantJobRun(tenant, TenantJobOutcome.TimedOut, 0, time.GetElapsedTime(started));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Only the type: a message could quote a query or a value.
            return new TenantJobRun(tenant, TenantJobOutcome.Failed, 0, time.GetElapsedTime(started), exception.GetType().Name);
        }
    }
}
