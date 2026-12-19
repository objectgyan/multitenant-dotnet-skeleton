using System.Security.Cryptography;
using Skeleton.Core.Idempotency;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// One idempotency key (idempotency_keys), primary key (tenant_id, key).
public sealed class IdempotencyKeyRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    public string Key { get; set; } = "";

    public byte[] Fingerprint { get; set; } = [];

    public string? Reply { get; set; }

    public string? Phase { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}

// Idempotency keys in Postgres. The key is unique on (tenant_id, key), with the tenant from
// app.tenant_id, so the same key from two tenants is two rows: neither can collide with the
// other, and neither insert can fail in a way that tells one tenant the other used it. A unique
// index on the key alone would: even with row-level security hiding the row, the second tenant's
// insert would hit the first tenant's key.
public sealed class PostgresIdempotencyStore(SkeletonDbContextFactory factory) : IIdempotencyStore
{
    private const string Tenant = TenantCommands.Tenant;

    // A new key, or one this tenant may take over: expired, or claimed by a request with the same
    // fingerprint that never finished.
    private const string ClaimSql = $"""
        INSERT INTO idempotency_keys AS k (tenant_id, key, fingerprint, created_at)
        VALUES ({Tenant}, @key, @fingerprint, @now)
        ON CONFLICT (tenant_id, key) DO UPDATE
            SET fingerprint = EXCLUDED.fingerprint, created_at = EXCLUDED.created_at, reply = NULL, phase = NULL, completed_at = NULL
            WHERE k.created_at < @expired
               OR (k.completed_at IS NULL AND k.created_at < @stale AND k.fingerprint = EXCLUDED.fingerprint)
        RETURNING 1
        """;

    private const string ReadSql = $"SELECT fingerprint, reply, phase, completed_at FROM idempotency_keys WHERE tenant_id = {Tenant} AND key = @key";

    private const string CompleteSql = $"""
        UPDATE idempotency_keys SET reply = @reply, phase = @phase, completed_at = @now
        WHERE tenant_id = {Tenant} AND key = @key AND completed_at IS NULL
        """;

    private const string ReleaseSql = $"DELETE FROM idempotency_keys WHERE tenant_id = {Tenant} AND key = @key AND completed_at IS NULL";

    public async Task<IdempotencyClaim> ClaimAsync(TenantContext tenant, string key, byte[] fingerprint, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        if (!IdempotencyKey.IsValid(key))
        {
            throw new ArgumentException("Not a valid idempotency key.", nameof(key));
        }

        await using var db = factory.Create(tenant);
        await using (var claim = await TenantCommands.CreateAsync(db, ClaimSql, cancellationToken))
        {
            claim.With("key", key).With("fingerprint", fingerprint).With("now", now)
                .With("expired", now - IdempotencyKey.Lifetime).With("stale", now - IdempotencyKey.StaleClaim);
            if (await claim.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return new IdempotencyClaim(IdempotencyClaimKind.Claimed);
            }
        }

        await using var read = await TenantCommands.CreateAsync(db, ReadSql, cancellationToken);
        read.With("key", key);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            // Released between the two statements: the client can send it again.
            return new IdempotencyClaim(IdempotencyClaimKind.InProgress);
        }

        if (!CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(0), fingerprint))
        {
            return new IdempotencyClaim(IdempotencyClaimKind.Mismatch);
        }

        return reader.IsDBNull(3)
            ? new IdempotencyClaim(IdempotencyClaimKind.InProgress)
            : new IdempotencyClaim(IdempotencyClaimKind.Replay, new IdempotentResult(reader.GetString(1), reader.GetString(2)));
    }

    public async Task CompleteAsync(TenantContext tenant, string key, IdempotentResult result, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        await using var db = factory.Create(tenant);
        await using var command = await TenantCommands.CreateAsync(db, CompleteSql, cancellationToken);
        command.With("reply", result.Reply).With("phase", result.Phase).With("now", now).With("key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReleaseAsync(TenantContext tenant, string key)
    {
        await using var db = factory.Create(tenant);
        await using var command = await TenantCommands.CreateAsync(db, ReleaseSql, CancellationToken.None);
        command.With("key", key);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
