using System.Text;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;

namespace Skeleton.Core.Tests.Webhooks;

public sealed class WorkshopWebhookTests
{
    private const string NorthsideKey = "northside-signing-key-0123456789abcdef";
    private const string HarbourKey = "harbour-signing-key-0123456789abcdef";

    private static readonly DateTimeOffset Now = new(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
    private static readonly Guid Booking = Guid.Parse("3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11");

    private static readonly TenantRecord Northside = Shop("shop-northside", "wh_test_northside0000000001");
    private static readonly TenantRecord Harbour = Shop("shop-harbour", "wh_test_harbour00000000001");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The signature

    [Fact]
    public void A_body_signed_with_the_key_verifies()
    {
        var body = Body();
        WebhookSignature.Verify([NorthsideKey], WebhookSignature.Create(NorthsideKey, Now, body), body, Now).ShouldBeNull();
    }

    [Fact]
    public void Another_key_a_changed_body_or_a_changed_timestamp_doesnt_verify()
    {
        var body = Body();
        var header = WebhookSignature.Create(NorthsideKey, Now, body);

        WebhookSignature.Verify([HarbourKey], header, body, Now).ShouldBe(WebhookRejection.SignatureMismatch);
        WebhookSignature.Verify([NorthsideKey], header, Body(day: "friday"), Now).ShouldBe(WebhookRejection.SignatureMismatch);

        var moved = header.Replace($"t={Now.ToUnixTimeSeconds()}", $"t={Now.ToUnixTimeSeconds() + 1}", StringComparison.Ordinal);
        WebhookSignature.Verify([NorthsideKey], moved, body, Now).ShouldBe(WebhookRejection.SignatureMismatch);
    }

    [Theory]
    [InlineData(-6)]
    [InlineData(6)]
    public void A_signature_more_than_five_minutes_off_is_stale(int minutes)
    {
        var body = Body();
        var header = WebhookSignature.Create(NorthsideKey, Now.AddMinutes(minutes), body);

        WebhookSignature.Verify([NorthsideKey], header, body, Now).ShouldBe(WebhookRejection.StaleSignature);
    }

    [Theory]
    [InlineData(null, WebhookRejection.MissingSignature)]
    [InlineData("", WebhookRejection.MissingSignature)]
    [InlineData("v1=00", WebhookRejection.MalformedSignature)]
    [InlineData("t=abc,v1=0000000000000000000000000000000000000000000000000000000000000000", WebhookRejection.MalformedSignature)]
    [InlineData("t=1797606000", WebhookRejection.MalformedSignature)]
    [InlineData("t=1797606000,v1=zz", WebhookRejection.MalformedSignature)]
    public void A_missing_or_malformed_header_is_refused(string? header, WebhookRejection expected)
    {
        WebhookSignature.Verify([NorthsideKey], header, Body(), Now).ShouldBe(expected);
    }

    [Fact]
    public void While_a_key_rotates_either_key_verifies()
    {
        var body = Body();
        WebhookSignature.Verify(["new-key-0123456789abcdef", NorthsideKey], WebhookSignature.Create(NorthsideKey, Now, body), body, Now).ShouldBeNull();
    }

    // The event

    [Fact]
    public void A_tenant_named_in_the_payload_is_ignored()
    {
        var parsed = WorkshopEvent.Parse(Body(extra: """, "tenantId": "shop-harbour", "shop": "shop-harbour" """));

        parsed.ShouldBe(new WorkshopEvent("evt_0001abcd", Booking, "tuesday"));
    }

    [Theory]
    [InlineData("""{ "id": "evt_0001abcd", "type": "booking.cancelled", "bookingId": "3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11", "dropOffDay": "tuesday" }""")]
    [InlineData("""{ "id": "x", "type": "booking.confirmed", "bookingId": "3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11", "dropOffDay": "tuesday" }""")]
    [InlineData("""{ "id": "evt_0001abcd", "type": "booking.confirmed", "bookingId": "not-a-guid", "dropOffDay": "tuesday" }""")]
    [InlineData("""{ "id": "evt_0001abcd", "type": "booking.confirmed", "bookingId": "3f1c0d5e-8a42-4f7e-9b1d-2c6a7e9f0a11", "dropOffDay": "sunday" }""")]
    [InlineData("""[1, 2]""")]
    [InlineData("""not json""")]
    [InlineData("")]
    public void A_malformed_event_is_refused(string body)
    {
        WorkshopEvent.Parse(Encoding.UTF8.GetBytes(body)).ShouldBeNull();
    }

    // The gate

    [Fact]
    public async Task The_tenant_comes_from_the_endpoint_and_its_own_key()
    {
        var body = Body(extra: """, "tenantId": "shop-harbour" """);
        var check = await Gate().CheckAsync(Northside.Webhooks!.EndpointId, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct);

        check.Rejection.ShouldBeNull();
        check.Tenant!.TenantId.ShouldBe(Northside.Id);
        check.Event!.BookingId.ShouldBe(Booking);
    }

    [Fact]
    public async Task One_tenants_key_cant_sign_for_another_tenants_endpoint()
    {
        var body = Body();
        var check = await Gate().CheckAsync(Harbour.Webhooks!.EndpointId, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct);

        check.Tenant.ShouldBeNull();
        check.Rejection.ShouldBe(WebhookRejection.SignatureMismatch);
    }

    [Theory]
    [InlineData("wh_test_nobody000000000000001", WebhookRejection.UnknownEndpoint)]
    [InlineData("../wh_test_northside0000000001", WebhookRejection.MalformedEndpoint)]
    [InlineData("", WebhookRejection.MalformedEndpoint)]
    public async Task An_unknown_or_malformed_endpoint_is_refused(string endpoint, WebhookRejection expected)
    {
        var body = Body();
        (await Gate().CheckAsync(endpoint, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct)).Rejection.ShouldBe(expected);
    }

    [Fact]
    public async Task A_tenant_without_a_signing_key_accepts_nothing()
    {
        var body = Body();
        var gate = new WorkshopWebhookGate(new Directory(), new Secrets(new() { ["tenant-shop-harbour--webhook-signing-key"] = HarbourKey }), new Cache(), new FixedClock());

        (await gate.CheckAsync(Northside.Webhooks!.EndpointId, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct)).Rejection.ShouldBe(WebhookRejection.NoSigningKey);
    }

    [Fact]
    public async Task The_body_is_read_only_after_the_signature_checks()
    {
        var body = Encoding.UTF8.GetBytes("not json");

        (await Gate().CheckAsync(Northside.Webhooks!.EndpointId, "t=1,v1=" + new string('0', 64), body, Ct)).Rejection.ShouldBe(WebhookRejection.StaleSignature);
        (await Gate().CheckAsync(Northside.Webhooks!.EndpointId, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct)).Rejection.ShouldBe(WebhookRejection.MalformedEvent);
    }

    [Fact]
    public async Task The_previous_key_still_works_during_a_rotation()
    {
        var body = Body();
        var secrets = new Secrets(new()
        {
            ["tenant-shop-northside--webhook-signing-key"] = "rotated-key-0123456789abcdef",
            ["tenant-shop-northside--webhook-signing-key-previous"] = NorthsideKey,
        });

        var check = await new WorkshopWebhookGate(new Directory(), secrets, new Cache(), new FixedClock()).CheckAsync(Northside.Webhooks!.EndpointId, WebhookSignature.Create(NorthsideKey, Now, body), body, Ct);
        check.Rejection.ShouldBeNull();
    }

    [Fact]
    public async Task A_tenants_keys_are_read_once_and_cached_under_that_tenant()
    {
        var secrets = Keys();
        var cache = new Cache();
        var gate = new WorkshopWebhookGate(new Directory(), secrets, cache, new FixedClock());
        var body = Body();

        for (var call = 0; call < 5; call++)
        {
            // Forged or not, a burst of calls reads the vault once.
            await gate.CheckAsync(Northside.Webhooks!.EndpointId, WebhookSignature.Create(call % 2 == 0 ? NorthsideKey : HarbourKey, Now, body), body, Ct);
        }

        await gate.CheckAsync(Harbour.Webhooks!.EndpointId, WebhookSignature.Create(HarbourKey, Now, body), body, Ct);

        secrets.Requested.Count(name => name.StartsWith("tenant-shop-northside--", StringComparison.Ordinal)).ShouldBe(2, "current and previous, once");
        secrets.Requested.Count(name => name.StartsWith("tenant-shop-harbour--", StringComparison.Ordinal)).ShouldBe(2);
        cache.Keys.ShouldBe(["tenant:shop-northside:webhook-signing-keys", "tenant:shop-harbour:webhook-signing-keys"], ignoreOrder: true);
    }

    private static WorkshopWebhookGate Gate() => new(new Directory(), Keys(), new Cache(), new FixedClock());

    private static Secrets Keys() => new(new()
    {
        ["tenant-shop-northside--webhook-signing-key"] = NorthsideKey,
        ["tenant-shop-harbour--webhook-signing-key"] = HarbourKey,
    });

    private static byte[] Body(string day = "tuesday", string extra = "") => Encoding.UTF8.GetBytes(
        $$"""{ "id": "evt_0001abcd", "type": "booking.confirmed", "bookingId": "{{Booking}}", "dropOffDay": "{{day}}"{{extra}} }""");

    private static TenantRecord Shop(string id, string endpoint) =>
        new(TenantId.Parse(id), id, new WebChatEntry($"pk_test_{id.Replace("-", "", StringComparison.Ordinal)}0000000001", [$"https://www.{id}.example.com"]), new WebhookEntry(endpoint));

    private sealed class Directory : ITenantDirectory
    {
        public ValueTask<TenantRecord?> FindByWidgetKeyAsync(string publicKey, CancellationToken cancellationToken) => ValueTask.FromResult<TenantRecord?>(null);

        public ValueTask<TenantRecord?> FindByWebhookEndpointAsync(string endpointId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new[] { Northside, Harbour }.SingleOrDefault(tenant => tenant.Webhooks?.EndpointId == endpointId));

        public ValueTask<TenantRecord?> FindAsync(TenantId id, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new[] { Northside, Harbour }.SingleOrDefault(tenant => tenant.Id == id));
    }

    // Named exactly as Key Vault names them, so the tenant part comes from the TenantContext.
    private sealed class Secrets(Dictionary<string, string> values) : ITenantSecrets
    {
        public List<string> Requested { get; } = [];

        public Task<string?> GetAsync(TenantContext tenant, string name, CancellationToken cancellationToken)
        {
            var full = TenantStorageNames.Secret(tenant, name);
            Requested.Add(full);
            return Task.FromResult(values.GetValueOrDefault(full));
        }
    }

    // Keyed the way MemoryTenantCache keys it.
    private sealed class Cache : ITenantCache
    {
        private readonly Dictionary<string, object?> _entries = [];

        public IReadOnlyCollection<string> Keys => _entries.Keys;

        public async Task<T> GetOrCreateAsync<T>(TenantContext tenant, string key, Func<CancellationToken, Task<T>> create, TimeSpan lifetime, CancellationToken cancellationToken)
        {
            var full = TenantStorageNames.CacheKey(tenant, key);
            if (_entries.TryGetValue(full, out var cached))
            {
                return (T)cached!;
            }

            var value = await create(cancellationToken);
            _entries[full] = value;
            return value;
        }

        public void Remove(TenantContext tenant, string key) => _entries.Remove(TenantStorageNames.CacheKey(tenant, key));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
