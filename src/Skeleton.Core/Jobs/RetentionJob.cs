using Skeleton.Core.Exports;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Jobs;

public sealed record RetentionCutoffs(DateTimeOffset IdempotencyKeys, DateTimeOffset WebhookEvents, DateTimeOffset Exports);

public sealed record PurgedRows(int IdempotencyKeys, int WebhookEvents, IReadOnlyList<BookingExport> Exports)
{
    public int Total => IdempotencyKeys + WebhookEvents + Exports.Count;
}

// Deletes one tenant's expired rows, as that tenant.
public interface ITenantRetention
{
    Task<PurgedRows> PurgeAsync(TenantContext tenant, RetentionCutoffs cutoffs, int batch, CancellationToken cancellationToken);
}

// Expired idempotency keys, handled webhook events and old exports, per tenant and as the tenant:
// row-level security scopes every delete, so the purge needs no wider rights than a request.
// Deleting an export deletes its file and ends every link to it, valid signature or not.
public sealed class RetentionJob(ITenantRetention retention, ITenantFileStore files, TimeProvider time) : ITenantJob
{
    public const int BatchSize = 1_000;

    public static readonly TimeSpan WebhookEventsKept = TimeSpan.FromDays(7);

    public static readonly TimeSpan ExportsKept = TimeSpan.FromDays(30);

    public string Name => "retention";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task<int> RunAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var purged = await retention.PurgeAsync(
            tenant,
            new RetentionCutoffs(now - Idempotency.IdempotencyKey.Lifetime, now - WebhookEventsKept, now - ExportsKept),
            BatchSize,
            cancellationToken).ConfigureAwait(false);

        // The rows are gone first, so no link works while a file waits to be deleted.
        foreach (var export in purged.Exports)
        {
            await files.DeleteAsync(tenant, export.Path, cancellationToken).ConfigureAwait(false);
        }

        return purged.Total;
    }
}
