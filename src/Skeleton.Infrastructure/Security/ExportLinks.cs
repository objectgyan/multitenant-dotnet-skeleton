using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Security;

// HMAC keys for export download links, by key ID, rotated like the session keys: new links are
// signed with the current key, older keys validate until they're removed. Separate from the
// session keys, so neither kind of token can be passed off as the other.
//
// "ExportLinks": { "CurrentKeyId": "...", "Keys": { "<id>": "<base64, 32+ bytes>" } }, from the
// platform Key Vault in Azure and user-secrets locally (shared by the API and the worker).
public sealed class ExportLinkKeys
{
    public const string Section = "ExportLinks";

    public const int MinimumKeyBytes = 32;

    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public ExportLinkKeys(string currentKeyId, IReadOnlyDictionary<string, byte[]> keys, bool ephemeral = false)
    {
        foreach (var (id, bytes) in keys)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Contains('.', StringComparison.Ordinal) || bytes.Length < MinimumKeyBytes)
            {
                throw new ArgumentException($"Export link key '{id}' needs an ID without '.' and at least {MinimumKeyBytes} bytes.", nameof(keys));
            }

            _keys[id] = bytes;
        }

        if (!_keys.ContainsKey(currentKeyId))
        {
            throw new ArgumentException($"The current export link key '{currentKeyId}' isn't among the keys.", nameof(currentKeyId));
        }

        CurrentKeyId = currentKeyId;
        IsEphemeral = ephemeral;
    }

    public string CurrentKeyId { get; }

    // A random key for this process only: links it signs work nowhere else.
    public bool IsEphemeral { get; }

    internal byte[] Current => _keys[CurrentKeyId];

    internal byte[]? Find(string keyId) => _keys.GetValueOrDefault(keyId);

    public static ExportLinkKeys Ephemeral() =>
        new("dev-ephemeral", new Dictionary<string, byte[]> { ["dev-ephemeral"] = RandomNumberGenerator.GetBytes(MinimumKeyBytes) }, ephemeral: true);

    // Development without keys gets ephemeral ones; anywhere else they must be configured.
    public static ExportLinkKeys From(IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var current = section["CurrentKeyId"];
        var keys = section.GetSection("Keys").GetChildren().ToDictionary(key => key.Key, key => Convert.FromBase64String(key.Value ?? ""));

        if (string.IsNullOrEmpty(current) || keys.Count == 0)
        {
            return isDevelopment
                ? Ephemeral()
                : throw new InvalidOperationException($"{Section}:CurrentKeyId and {Section}:Keys must be configured (Key Vault in Azure, user-secrets locally).");
        }

        return new ExportLinkKeys(current, keys);
    }
}

public enum ExportLinkProblem
{
    Malformed,
    UnknownKey,
    BadSignature,
    WrongPurpose,
    Expired,
}

public sealed record ExportLinkCheck(TenantId Tenant, Guid ExportId, ExportLinkProblem? Problem)
{
    public bool IsValid => Problem is null;
}

// A signed, expiring download link to one export: "v1.<key ID>.<payload>.<signature>", where the
// payload is "export|<tenant>|<export ID>|<expiry>" and the signature is HMAC-SHA256 over everything
// before it. It names the tenant and the export, never a file path. The signature only says the
// platform issued it: the download still checks, at download time, that the tenant exists and
// that the export is that tenant's and still kept (README checkpoint 14).
public sealed class ExportLinkService(ExportLinkKeys keys, TimeProvider time)
{
    public const string Purpose = "export";

    public const int MaxTokenLength = 512;

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(1);

    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    private const string Version = "v1";

    public bool IsEphemeral => keys.IsEphemeral;

    public string Create(TenantContext tenant, Guid exportId, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), $"A download link lasts up to {MaxLifetime.TotalHours:N0} hours.");
        }

        var expires = (time.GetUtcNow() + lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{Purpose}|{tenant.TenantId.Value}|{exportId:N}|{expires}"));
        var signed = $"{Version}.{keys.CurrentKeyId}.{payload}";
        return $"{signed}.{Base64Url.EncodeToString(Sign(keys.Current, signed))}";
    }

    public ExportLinkCheck Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return Fail(ExportLinkProblem.Malformed);
        }

        var parts = token.Split('.');
        if (parts.Length != 4 || parts[0] != Version)
        {
            return Fail(ExportLinkProblem.Malformed);
        }

        if (keys.Find(parts[1]) is not { } key)
        {
            return Fail(ExportLinkProblem.UnknownKey);
        }

        byte[] signature;
        byte[] payload;
        try
        {
            signature = Base64Url.DecodeFromChars(parts[3]);
            payload = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (FormatException)
        {
            return Fail(ExportLinkProblem.Malformed);
        }

        // Fixed-time, and before anything in the payload is trusted.
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign(key, $"{parts[0]}.{parts[1]}.{parts[2]}")))
        {
            return Fail(ExportLinkProblem.BadSignature);
        }

        var fields = Encoding.UTF8.GetString(payload).Split('|');
        if (fields.Length != 4
            || !TenantId.TryParse(fields[1], out var tenant)
            || !Guid.TryParseExact(fields[2], "N", out var exportId)
            || !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            return Fail(ExportLinkProblem.Malformed);
        }

        if (fields[0] != Purpose)
        {
            return Fail(ExportLinkProblem.WrongPurpose);
        }

        if (time.GetUtcNow().ToUnixTimeSeconds() >= expires)
        {
            return Fail(ExportLinkProblem.Expired);
        }

        return new ExportLinkCheck(tenant, exportId, null);
    }

    private static byte[] Sign(byte[] key, string signed) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signed));

    private static ExportLinkCheck Fail(ExportLinkProblem problem) => new(default, Guid.Empty, problem);
}
