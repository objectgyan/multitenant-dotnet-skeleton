using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Idempotency;

// The Idempotency-Key header on a write (README checkpoint 15). A key is unique per tenant, never
// globally: two tenants' clients picking the same key get their own results, and a reused key
// can't tell one tenant that another used it. The tenant is the request's TenantContext; the key
// store reads it from the connection, never from the request.
public static partial class IdempotencyKey
{
    public const string Header = "Idempotency-Key";

    // On a response replayed from the store.
    public const string ReplayedHeader = "Idempotent-Replayed";

    // How long a key's result is kept and replayed.
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    // A claim whose request never finished (the replica died) may be taken over after this, by a
    // request with the same fingerprint.
    public static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(1);

    public static bool IsValid([NotNullWhen(true)] string? key) => key is not null && Pattern().IsMatch(key);

    // What the request asked for: method, the canonical target and the body's meaning. A key sent
    // again with a different fingerprint is refused with 422, so it can't be turned into a way of
    // reading what an earlier request got.
    public static byte[] Fingerprint(string method, string target, string body)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(body);
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{method}\n{target}\n{body}"));
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._:-]{8,128}\z")]
    private static partial Regex Pattern();
}

// A stored result: what the client got the first time. Never a bearer token: those are issued
// again on a replay.
public sealed record IdempotentResult(string Reply, string Phase);

public enum IdempotencyClaimKind
{
    // This request owns the key: do the work, then Complete or Release.
    Claimed,

    // The same request already finished: send its result again.
    Replay,

    // The same request is still running.
    InProgress,

    // The key was used for a different request (another body or target).
    Mismatch,
}

public sealed record IdempotencyClaim(IdempotencyClaimKind Kind, IdempotentResult? Result = null);

// Keys and their results, one table, primary key (tenant_id, key).
public interface IIdempotencyStore
{
    Task<IdempotencyClaim> ClaimAsync(TenantContext tenant, string key, byte[] fingerprint, DateTimeOffset now, CancellationToken cancellationToken);

    Task CompleteAsync(TenantContext tenant, string key, IdempotentResult result, DateTimeOffset now, CancellationToken cancellationToken);

    // The work failed or was refused (429, 503, 409): the key is freed, so the client can retry
    // with it. Not cancellable, so a cancelled request still frees its key.
    Task ReleaseAsync(TenantContext tenant, string key);
}
