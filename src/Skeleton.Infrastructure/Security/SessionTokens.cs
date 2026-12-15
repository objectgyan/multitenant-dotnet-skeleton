using System.Security.Claims;
using System.Security.Cryptography;
using Skeleton.Core.Tenancy;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Skeleton.Infrastructure.Security;

// HMAC keys for session tokens, by key ID. New tokens are signed with the current key; older
// keys still validate until they're removed, which is how keys rotate. In Azure the keys come
// from Key Vault; locally from user-secrets. Never from the repo.
public sealed class SessionSigningKeys
{
    public const int MinimumKeyBytes = 32;

    private readonly Dictionary<string, SymmetricSecurityKey> _keys = new(StringComparer.Ordinal);

    public SessionSigningKeys(string currentKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        foreach (var (id, bytes) in keys)
        {
            if (string.IsNullOrWhiteSpace(id) || bytes.Length < MinimumKeyBytes)
            {
                throw new ArgumentException($"Session signing key '{id}' must have an ID and at least {MinimumKeyBytes} bytes.", nameof(keys));
            }

            _keys[id] = new SymmetricSecurityKey(bytes) { KeyId = id };
        }

        if (!_keys.ContainsKey(currentKeyId))
        {
            throw new ArgumentException($"The current session signing key '{currentKeyId}' isn't among the keys.", nameof(currentKeyId));
        }

        CurrentKeyId = currentKeyId;
    }

    public string CurrentKeyId { get; }

    internal SymmetricSecurityKey Current => _keys[CurrentKeyId];

    internal SymmetricSecurityKey? Find(string? keyId) => keyId is null ? null : _keys.GetValueOrDefault(keyId);

    // A random key that lives as long as the process: for Development only, so no key is ever
    // committed. Tokens stop working on restart.
    public static SessionSigningKeys Ephemeral() =>
        new("dev-ephemeral", new Dictionary<string, byte[]> { ["dev-ephemeral"] = RandomNumberGenerator.GetBytes(MinimumKeyBytes) });
}

public sealed record IssuedSessionToken(string Token, DateTimeOffset ExpiresAt);

public enum SessionTokenProblem
{
    Malformed,
    UnknownKey,
    BadSignature,
    Expired,
    WrongAudience,
    WrongIssuer,
    MissingClaims,
}

public sealed record SessionTokenCheck(TenantId TenantId, Guid SessionId, SessionTokenProblem? Problem)
{
    public bool IsValid => Problem is null;
}

// The web chat session token in the README: a JWT signed with HMAC-SHA256,
// with a key ID for rotation, claims tid (tenant) and sid (session), audience skeleton-chat and
// a 30-minute expiry that each response refreshes.
public sealed class SessionTokenService(SessionSigningKeys keys, TimeProvider time)
{
    public const string Audience = "skeleton-chat";
    public const string Issuer = "skeleton";
    public const string TenantClaim = "tid";
    public const string SessionClaim = "sid";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };

    public IssuedSessionToken Issue(TenantContext tenant, Guid sessionId)
    {
        var now = time.GetUtcNow();
        var expires = now + Lifetime;

        var token = _handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [TenantClaim] = tenant.TenantId.Value,
                [SessionClaim] = sessionId.ToString("D"),
            },
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.HmacSha256),
        });

        return new IssuedSessionToken(token, expires);
    }

    public async Task<SessionTokenCheck> ValidateAsync(string token)
    {
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeyResolver = (_, _, keyId, _) => keys.Find(keyId) is { } key ? [key] : [],
            LifetimeValidator = (notBefore, expires, _, _) =>
            {
                var now = time.GetUtcNow().UtcDateTime;
                return expires is { } end && now <= end + ClockSkew && (notBefore is not { } start || now >= start - ClockSkew);
            },
        };

        TokenValidationResult result;
        try
        {
            result = await _handler.ValidateTokenAsync(token, parameters).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The token is attacker-supplied: anything the parser throws is a refusal (401), never a 500.
            return Fail(SessionTokenProblem.Malformed);
        }

        if (!result.IsValid)
        {
            return Fail(result.Exception switch
            {
                SecurityTokenSignatureKeyNotFoundException => SessionTokenProblem.UnknownKey,
                SecurityTokenInvalidSignatureException => SessionTokenProblem.BadSignature,
                SecurityTokenInvalidLifetimeException or SecurityTokenExpiredException or SecurityTokenNotYetValidException => SessionTokenProblem.Expired,
                SecurityTokenInvalidAudienceException => SessionTokenProblem.WrongAudience,
                SecurityTokenInvalidIssuerException => SessionTokenProblem.WrongIssuer,
                SecurityTokenInvalidAlgorithmException => SessionTokenProblem.BadSignature,
                _ => SessionTokenProblem.Malformed,
            });
        }

        var claims = result.ClaimsIdentity;
        if (!TenantId.TryParse(claims.FindFirst(TenantClaim)?.Value, out var tenantId)
            || !Guid.TryParse(claims.FindFirst(SessionClaim)?.Value, out var sessionId))
        {
            return Fail(SessionTokenProblem.MissingClaims);
        }

        return new SessionTokenCheck(tenantId, sessionId, null);
    }

    private static SessionTokenCheck Fail(SessionTokenProblem problem) => new(default, Guid.Empty, problem);
}
