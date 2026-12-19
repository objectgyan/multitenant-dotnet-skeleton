using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Tests.Tenancy;

// Fictional shops on example.com subdomains.
public sealed class TenancyTests
{
    private static readonly TenantRecord Northside = Shop("shop-northside", "pk_test_northside00000000001", "northside.example.com");
    private static readonly TenantRecord Harbour = Shop("shop-harbour", "pk_test_harbour000000000001", "harbourbikes.example.com");

    private readonly TenantResolver _resolver = new(new FakeDirectory([Northside, Harbour]));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // IDs and context

    [Theory]
    [InlineData("shop-northside")]
    [InlineData("abc")]
    [InlineData("tenant-42")]
    public void Accepts_tenant_ids(string value) => TenantId.Parse(value).Value.ShouldBe(value);

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("Shop-North")]
    [InlineData("-shop")]
    [InlineData("shop north")]
    [InlineData("shop_north")]
    [InlineData("shop-north;drop")]
    public void Refuses_malformed_tenant_ids(string value) => TenantId.TryParse(value, out _).ShouldBeFalse();

    [Fact]
    public void A_tenant_context_needs_a_tenant() =>
        Should.Throw<ArgumentException>(() => new TenantContext(default));

    // Origins

    [Theory]
    [InlineData("https://www.northside.example.com", "https://www.northside.example.com")]
    [InlineData("https://WWW.Northside.Example.com/", "https://www.northside.example.com")]
    [InlineData("https://www.northside.example.com:443", "https://www.northside.example.com")]
    [InlineData("https://www.northside.example.com:8443", "https://www.northside.example.com:8443")]
    [InlineData("http://localhost:5173", "http://localhost:5173")]
    [InlineData("http://127.0.0.1:5173", "http://127.0.0.1:5173")]
    public void Normalizes_origins(string value, string expected)
    {
        WebOrigin.TryNormalize(value, out var origin).ShouldBeTrue();
        origin.ShouldBe(expected);
    }

    [Theory]
    [InlineData("http://www.northside.example.com")]
    [InlineData("https://www.northside.example.com/chat")]
    [InlineData("https://www.northside.example.com?x=1")]
    [InlineData("https://user@www.northside.example.com")]
    [InlineData("null")]
    [InlineData("www.northside.example.com")]
    [InlineData("")]
    public void Refuses_origins_that_arent_plain_https(string value) => WebOrigin.TryNormalize(value, out _).ShouldBeFalse();

    // Tenant records

    [Theory]
    [InlineData("pk_live_")]
    [InlineData("pk_live_short")]
    [InlineData("xk_live_northside00000000001")]
    [InlineData("pk_live_north-side-000000001")]
    public void Refuses_malformed_widget_keys(string key) =>
        Should.Throw<ArgumentException>(() => new WebChatEntry(key, ["https://www.northside.example.com"]));

    [Fact]
    public void Web_chat_needs_an_allowed_https_origin()
    {
        Should.Throw<ArgumentException>(() => new WebChatEntry("pk_live_northside00000000001", []));
        Should.Throw<ArgumentException>(() => new WebChatEntry("pk_live_northside00000000001", ["http://www.northside.example.com"]));
    }

    [Fact]
    public void A_tenant_needs_a_display_name() =>
        Should.Throw<ArgumentException>(() => new TenantRecord(TenantId.Parse("shop-x"), " ", Northside.WebChat));

    // Entry

    [Fact]
    public async Task The_widget_key_and_an_allowed_origin_resolve_one_tenant()
    {
        var resolution = await _resolver.ResolveWebChatAsync("pk_test_harbour000000000001", "https://WWW.harbourbikes.example.com", Ct);

        resolution.Tenant.ShouldBe(Harbour);
        resolution.Rejection.ShouldBeNull();
    }

    [Theory]
    [InlineData(null, "https://www.northside.example.com", EntryRejection.MissingKey)]
    [InlineData(" ", "https://www.northside.example.com", EntryRejection.MissingKey)]
    [InlineData("pk_test_northside00000000001", null, EntryRejection.MissingOrigin)]
    [InlineData("pk_test_unknown000000000001", "https://www.northside.example.com", EntryRejection.UnknownKey)]
    [InlineData("pk_test_northside00000000001", "https://www.harbourbikes.example.com", EntryRejection.OriginNotAllowed)]
    [InlineData("pk_test_northside00000000001", "https://www.northside.example.com.attacker.example.net", EntryRejection.OriginNotAllowed)]
    [InlineData("pk_test_northside00000000001", "http://www.northside.example.com", EntryRejection.OriginNotAllowed)]
    [InlineData("pk_test_northside00000000001", "null", EntryRejection.OriginNotAllowed)]
    public async Task Entry_fails_closed(string? key, string? origin, EntryRejection rejection)
    {
        var resolution = await _resolver.ResolveWebChatAsync(key, origin, Ct);

        resolution.Tenant.ShouldBeNull();
        resolution.Rejection.ShouldBe(rejection);
    }

    [Fact]
    public async Task Localhost_is_allowed_only_under_the_development_policy()
    {
        var local = Shop("shop-local", "pk_test_local00000000000001", "local.example.com", "http://localhost:5173");
        var directory = new FakeDirectory([local]);

        (await new TenantResolver(directory, OriginPolicy.Production).ResolveWebChatAsync(local.WebChat.PublicKey, "http://localhost:5173", Ct))
            .Rejection.ShouldBe(EntryRejection.OriginNotAllowed);
        (await new TenantResolver(directory, OriginPolicy.Development).ResolveWebChatAsync(local.WebChat.PublicKey, "http://localhost:5173", Ct))
            .Tenant.ShouldBe(local);
    }

    [Fact]
    public void A_session_expires_after_its_maximum_age()
    {
        var created = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var session = new ChatSession(Guid.NewGuid(), Northside.Id, created);

        session.HasExpired(created + ChatSession.MaxAge).ShouldBeFalse();
        session.HasExpired(created + ChatSession.MaxAge + TimeSpan.FromSeconds(1)).ShouldBeTrue();
    }

    private static TenantRecord Shop(string id, string key, string domain, params string[] extraOrigins) =>
        new(TenantId.Parse(id), id, new WebChatEntry(key, [$"https://www.{domain}", .. extraOrigins]));

    private sealed class FakeDirectory(IReadOnlyList<TenantRecord> tenants) : ITenantDirectory
    {
        public ValueTask<TenantRecord?> FindByWidgetKeyAsync(string publicKey, CancellationToken cancellationToken) =>
            ValueTask.FromResult(tenants.SingleOrDefault(tenant => tenant.WebChat.PublicKey == publicKey));

        public ValueTask<TenantRecord?> FindByWebhookEndpointAsync(string endpointId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(tenants.SingleOrDefault(tenant => tenant.Webhooks?.EndpointId == endpointId));

        public ValueTask<TenantRecord?> FindAsync(TenantId id, CancellationToken cancellationToken) =>
            ValueTask.FromResult(tenants.SingleOrDefault(tenant => tenant.Id == id));
    }
}
