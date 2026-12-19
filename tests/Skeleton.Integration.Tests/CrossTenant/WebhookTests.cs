using System.Net;
using System.Security.Cryptography;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite, webhooks (README checkpoint 13), through the real API. The tenant comes from
// the endpoint and the tenant's own signing key, never from the payload; one shop's key can't sign
// for another shop's endpoint; event IDs are unique per shop; and one shop flooding its endpoint
// fills only its own queue.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class WebhookTests(TenantDatabaseFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_signed_event_is_queued_for_the_endpoints_tenant_whatever_the_payload_says()
    {
        using var api = new TestApi(db);
        var eventId = NewEventId();
        var body = TestApi.BookingConfirmed(eventId, Guid.NewGuid(), extra: """, "tenantId": "shop-harbour", "shop": "shop-harbour" """);

        using var response = await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, body, TestApi.NorthsideWebhookKey);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountAsync("shop-northside", eventId)).ShouldBe(1);
        (await CountAsync("shop-harbour", eventId)).ShouldBe(0);
    }

    [Fact]
    public async Task One_shops_key_cant_sign_for_another_shops_endpoint()
    {
        using var api = new TestApi(db);
        var eventId = NewEventId();

        using var response = await api.PostWebhookAsync(TestApi.Harbour.WebhookEndpoint, TestApi.BookingConfirmed(eventId, Guid.NewGuid()), TestApi.NorthsideWebhookKey);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await db.CountAsOwnerAsync("SELECT count(*) FROM webhook_events WHERE event_id = @event", ("event", eventId))).ShouldBe(0);
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4006 && entry.Message.Contains(nameof(WebhookRejection.SignatureMismatch), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_refusal_of_the_caller_looks_the_same()
    {
        using var api = new TestApi(db);
        var body = TestApi.BookingConfirmed(NewEventId(), Guid.NewGuid());
        var attempts = new (string Endpoint, string? Key, DateTimeOffset? At)[]
        {
            ("wh_test_nobody000000000000001", TestApi.NorthsideWebhookKey, null),
            (TestApi.Northside.WebhookEndpoint, null, null),
            (TestApi.Northside.WebhookEndpoint, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), null),
            (TestApi.Northside.WebhookEndpoint, TestApi.NorthsideWebhookKey, api.Clock.Now.AddMinutes(-10)),
            ("not-an-endpoint", TestApi.NorthsideWebhookKey, null),
        };

        var bodies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (endpoint, key, at) in attempts)
        {
            using var response = await api.PostWebhookAsync(endpoint, body, key, at);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            bodies.Add(TestApi.WithoutTraceId(await response.Content.ReadAsStringAsync(Ct)));
        }

        bodies.Count.ShouldBe(1, "an outsider can't tell an unknown endpoint from a wrong key or an old signature");
        api.Logs.Security.Count(entry => entry.EventId.Id == 4006).ShouldBe(attempts.Length);
    }

    [Fact]
    public async Task A_redelivered_event_is_accepted_once()
    {
        using var api = new TestApi(db);
        var eventId = NewEventId();
        var body = TestApi.BookingConfirmed(eventId, Guid.NewGuid());

        for (var delivery = 0; delivery < 3; delivery++)
        {
            using var response = await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, body, TestApi.NorthsideWebhookKey);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        (await CountAsync("shop-northside", eventId)).ShouldBe(1);
    }

    [Fact]
    public async Task Event_ids_are_unique_per_shop_not_across_shops()
    {
        using var api = new TestApi(db);
        var eventId = NewEventId();

        using (var northside = await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, TestApi.BookingConfirmed(eventId, Guid.NewGuid()), TestApi.NorthsideWebhookKey))
        using (var harbour = await api.PostWebhookAsync(TestApi.Harbour.WebhookEndpoint, TestApi.BookingConfirmed(eventId, Guid.NewGuid()), TestApi.HarbourWebhookKey))
        {
            northside.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            harbour.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        (await CountAsync("shop-northside", eventId)).ShouldBe(1);
        (await CountAsync("shop-harbour", eventId)).ShouldBe(1);
    }

    [Fact]
    public async Task A_shop_with_a_full_queue_gets_429_while_another_shop_is_still_accepted()
    {
        var settings = TenantDatabaseFixture.NewTenantSettings("flood");
        var flood = new TenantContext(TenantId.Parse(settings.TenantId));
        await db.Settings.SaveIfChangedAsync(flood, settings, "test", Ct);
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var api = new TestApi(db, new TestApiOptions { WebhookKeys = new Dictionary<string, string> { [settings.TenantId] = key } });

        await db.ExecuteAsOwnerAsync($"""
            DELETE FROM webhook_events WHERE tenant_id = '{settings.TenantId}';
            INSERT INTO webhook_events (tenant_id, id, event_id, booking_id, drop_off_day, status, received_at)
            SELECT '{settings.TenantId}', gen_random_uuid(), 'evt_fill' || n, gen_random_uuid(), 'monday', 'Pending', now()
            FROM generate_series(1, {WebhookLimits.MaxPending}) AS n;
            """);

        using (var full = await api.PostWebhookAsync(settings.Webhooks!.EndpointId, TestApi.BookingConfirmed(NewEventId(), Guid.NewGuid()), key))
        {
            full.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            full.Headers.RetryAfter.ShouldNotBeNull();
        }

        using (var other = await api.PostWebhookAsync(TestApi.Harbour.WebhookEndpoint, TestApi.BookingConfirmed(NewEventId(), Guid.NewGuid()), TestApi.HarbourWebhookKey))
        {
            other.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        (await db.CountAsOwnerAsync($"SELECT count(*) FROM webhook_events WHERE tenant_id = '{settings.TenantId}'")).ShouldBe(WebhookLimits.MaxPending);
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4009 && entry.Message.Contains(settings.TenantId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_body_over_the_limit_is_refused_before_it_is_checked()
    {
        using var api = new TestApi(db);
        var body = TestApi.BookingConfirmed(NewEventId(), Guid.NewGuid(), extra: $", \"padding\": \"{new string('x', WorkshopEvent.MaxBodyBytes)}\"");

        using var response = await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, body, TestApi.NorthsideWebhookKey);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task A_signed_body_that_isnt_an_event_is_a_bad_request_and_queues_nothing()
    {
        using var api = new TestApi(db);

        using var response = await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, """{ "type": "booking.confirmed" }""", TestApi.NorthsideWebhookKey);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static string NewEventId() => "evt_" + Guid.NewGuid().ToString("N");

    private Task<long> CountAsync(string tenant, string eventId) =>
        db.CountAsOwnerAsync("SELECT count(*) FROM webhook_events WHERE tenant_id = @tenant AND event_id = @event", ("tenant", tenant), ("event", eventId));
}
