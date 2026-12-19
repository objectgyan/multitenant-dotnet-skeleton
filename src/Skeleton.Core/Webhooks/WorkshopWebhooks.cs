using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skeleton.Core.Conversation;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Webhooks;

// How a tenant's workshop system reaches the platform: its webhook endpoint ID, which is in the
// URL it posts to. Like the widget key it isn't a secret; the tenant's own signing key is what
// proves a call came from that tenant's system (README checkpoint 13).
public sealed partial class WebhookEntry
{
    public WebhookEntry(string endpointId)
    {
        if (!IsEndpointId(endpointId))
        {
            throw new ArgumentException("A webhook endpoint ID is 'wh_live_' or 'wh_test_' followed by 16 to 64 letters or digits.", nameof(endpointId));
        }

        EndpointId = endpointId;
    }

    public string EndpointId { get; }

    public static bool IsEndpointId([NotNullWhen(true)] string? value) => value is not null && EndpointIdPattern().IsMatch(value);

    [GeneratedRegex(@"\Awh_(live|test)_[A-Za-z0-9]{16,64}\z")]
    private static partial Regex EndpointIdPattern();
}

// The Webhook-Signature header: "t=<unix seconds>,v1=<hex HMAC-SHA256>", where the HMAC is over
// "<t>.<raw body>" with the tenant's signing key. Several v1 values may be sent while a key
// rotates. The timestamp is signed too, so an old call can't be replayed with a new one.
public static class WebhookSignature
{
    public const string Header = "Webhook-Signature";

    public const int MaxHeaderLength = 1_024;

    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static string Create(string key, DateTimeOffset at, ReadOnlySpan<byte> body)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var timestamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"t={timestamp},v1={Convert.ToHexStringLower(Mac(key, timestamp, body))}";
    }

    public static WebhookRejection? Verify(IReadOnlyList<string> keys, string? header, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (string.IsNullOrEmpty(header))
        {
            return WebhookRejection.MissingSignature;
        }

        if (header.Length > MaxHeaderLength)
        {
            return WebhookRejection.MalformedSignature;
        }

        string? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            switch (part.Split('=', 2))
            {
                case ["t", var value] when timestamp is null:
                    timestamp = value;
                    break;
                case ["v1", var value] when value.Length == 64 && TryHex(value, out var bytes):
                    signatures.Add(bytes);
                    break;
            }
        }

        if (timestamp is null || signatures.Count == 0
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return WebhookRejection.MalformedSignature;
        }

        if ((now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > Tolerance)
        {
            return WebhookRejection.StaleSignature;
        }

        // Every key against every signature, each compared in fixed time, so timing says nothing
        // about which key or how much of a signature matched.
        var matched = false;
        foreach (var key in keys)
        {
            var expected = Mac(key, timestamp, body);
            foreach (var signature in signatures)
            {
                matched |= CryptographicOperations.FixedTimeEquals(expected, signature);
            }
        }

        return matched ? null : WebhookRejection.SignatureMismatch;
    }

    private static byte[] Mac(string key, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), message);
    }

    private static bool TryHex(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromHexString(value);
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}

// One event from a tenant's workshop system: the shop's mechanic confirmed a booking for a drop-off
// day. Only these fields are read. Anything else in the payload, a "tenantId" or "shop" included,
// is ignored: the tenant comes from the endpoint and the signing key, never from what the body says.
public sealed partial record WorkshopEvent(string EventId, Guid BookingId, string DropOffDay)
{
    public const string BookingConfirmed = "booking.confirmed";

    public const int MaxBodyBytes = 16 * 1024;

    public static WorkshopEvent? Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length is 0 or > MaxBodyBytes)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "id") is not { } id || !EventIdPattern().IsMatch(id)
                || Text(root, "type") != BookingConfirmed
                || !Guid.TryParse(Text(root, "bookingId"), out var booking)
                || !(BookingForm.Default.Find(BookingForm.PreferredDay)?.TryNormalize(Text(root, "dropOffDay"), out var day) ?? false))
            {
                return null;
            }

            return new WorkshopEvent(id, booking, day);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"\Aevt_[A-Za-z0-9_-]{8,64}\z")]
    private static partial Regex EventIdPattern();
}

public enum WebhookRejection
{
    MalformedEndpoint,
    UnknownEndpoint,
    NoSigningKey,
    MissingSignature,
    MalformedSignature,
    StaleSignature,
    SignatureMismatch,
    MalformedEvent,
}

public sealed record WebhookCheck(TenantContext? Tenant, WorkshopEvent? Event, WebhookRejection? Rejection)
{
    public static WebhookCheck Reject(WebhookRejection reason) => new(null, null, reason);
}

// The webhook entry row of the isolation trace. The endpoint ID maps to one tenant; that tenant's
// own signing key (its Key Vault secret, current or previous) must have signed this body within
// the last five minutes; only then is the body read. One tenant's key can't sign for another
// tenant's endpoint, and a payload can't name its tenant.
//
// A tenant's keys are cached for KeyLifetime under a tenant-scoped key, so a burst of calls to one
// endpoint, forged or not, doesn't become a burst of reads on the Key Vault every tenant shares. A
// rotated key takes effect within that time; the previous key keeps verifying meanwhile.
public sealed class WorkshopWebhookGate(ITenantDirectory directory, ITenantSecrets secrets, ITenantCache cache, TimeProvider time)
{
    public const string SigningKey = "webhook-signing-key";

    // Accepted alongside the current key while a rotation is under way.
    public const string PreviousSigningKey = "webhook-signing-key-previous";

    public static readonly TimeSpan KeyLifetime = TimeSpan.FromMinutes(5);

    private const string KeysCacheKey = "webhook-signing-keys";

    public async Task<WebhookCheck> CheckAsync(string? endpointId, string? signature, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (!WebhookEntry.IsEndpointId(endpointId))
        {
            return WebhookCheck.Reject(WebhookRejection.MalformedEndpoint);
        }

        var record = await directory.FindByWebhookEndpointAsync(endpointId, cancellationToken).ConfigureAwait(false);
        if (record?.Webhooks?.EndpointId != endpointId)
        {
            return WebhookCheck.Reject(WebhookRejection.UnknownEndpoint);
        }

        var tenant = new TenantContext(record.Id);
        var keys = await cache.GetOrCreateAsync(tenant, KeysCacheKey, token => SigningKeysAsync(tenant, token), KeyLifetime, cancellationToken).ConfigureAwait(false);
        if (keys.Count == 0)
        {
            return WebhookCheck.Reject(WebhookRejection.NoSigningKey);
        }

        if (WebhookSignature.Verify(keys, signature, body.Span, time.GetUtcNow()) is { } rejection)
        {
            return WebhookCheck.Reject(rejection);
        }

        return WorkshopEvent.Parse(body.Span) is { } parsed
            ? new WebhookCheck(tenant, parsed, null)
            : WebhookCheck.Reject(WebhookRejection.MalformedEvent);
    }

    private async Task<IReadOnlyList<string>> SigningKeysAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var keys = new List<string>(2);
        foreach (var name in new[] { SigningKey, PreviousSigningKey })
        {
            if (await secrets.GetAsync(tenant, name, cancellationToken).ConfigureAwait(false) is { Length: > 0 } key)
            {
                keys.Add(key);
            }
        }

        return keys;
    }
}

public enum WebhookEnqueueOutcome
{
    Accepted,

    // The same event ID was already received for this tenant: a retried delivery, or a replay.
    Duplicate,

    // The tenant already has WebhookLimits.MaxPending events waiting: its system is told to slow down, and
    // nothing it sends can grow the queue the worker shares with every other tenant.
    Full,
}

public enum WebhookEventStatus
{
    Pending,
    Applied,
    Rejected,
}

public static class WebhookLimits
{
    // Events one tenant may have waiting for the worker.
    public const int MaxPending = 1_000;
}

public sealed record QueuedWebhookEvent(Guid Id, string EventId, Guid BookingId, string DropOffDay);

// Accepted events for one tenant, waiting for the worker. Every call is scoped to the given
// tenant; event IDs are unique per tenant, so two tenants' systems can use the same ones.
public interface IWebhookInbox
{
    Task<WebhookEnqueueOutcome> EnqueueAsync(TenantContext tenant, WorkshopEvent workshopEvent, DateTimeOffset now, CancellationToken cancellationToken);

    // Pending events not claimed by another worker in the last lease, oldest first, at most batch.
    Task<IReadOnlyList<QueuedWebhookEvent>> ClaimAsync(TenantContext tenant, int batch, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken);

    Task MarkAsync(TenantContext tenant, Guid id, WebhookEventStatus status, DateTimeOffset now, CancellationToken cancellationToken);
}

public enum ConfirmOutcome
{
    Confirmed,

    // No such booking for this tenant: another tenant's, or none at all. The two look the same.
    UnknownBooking,

    // The booking is still being collected.
    NotRequested,
}

// Confirmed drop-off days, recorded as the tenant against its own sessions only.
public interface IBookingConfirmations
{
    Task<ConfirmOutcome> ConfirmAsync(TenantContext tenant, Guid bookingId, string dropOffDay, string eventId, DateTimeOffset now, CancellationToken cancellationToken);
}

// Applies one tenant's queued workshop events. The booking ID comes from the payload, so it's
// looked up as the tenant: a booking that isn't this tenant's is never found, and the event is
// rejected rather than applied anywhere else.
public sealed class WebhookEventJob(IWebhookInbox inbox, IBookingConfirmations confirmations, TimeProvider time) : ITenantJob
{
    public const int BatchSize = 100;

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public string Name => "webhook-events";

    public TimeSpan Interval => TimeSpan.FromSeconds(5);

    public async Task<int> RunAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        var events = await inbox.ClaimAsync(tenant, BatchSize, Lease, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        foreach (var queued in events)
        {
            var outcome = await confirmations.ConfirmAsync(tenant, queued.BookingId, queued.DropOffDay, queued.EventId, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            var status = outcome == ConfirmOutcome.Confirmed ? WebhookEventStatus.Applied : WebhookEventStatus.Rejected;
            await inbox.MarkAsync(tenant, queued.Id, status, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }

        return events.Count;
    }
}
