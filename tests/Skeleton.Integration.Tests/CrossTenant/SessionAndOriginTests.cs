using System.Net;
using System.Net.Http.Json;
using Skeleton.Api.Chat;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite: shop B's session can't be read or written with shop A's token, and a chat
// can't start from an origin that isn't on the shop's allowlist. CI fails if any of these succeed.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class SessionAndOriginTests(TenantDatabaseFixture db) : IDisposable
{
    private readonly TestApi _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Shop_As_token_cant_read_shop_Bs_session()
    {
        var northside = await _api.StartAsync(TestApi.Northside);
        var harbour = await _api.StartAsync(TestApi.Harbour);

        using var response = await _api.GetAsync(harbour.SessionId, northside.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain("Harbour");
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4003 && entry.Message.Contains("OtherSession"));
    }

    [Fact]
    public async Task Shop_As_token_cant_write_to_shop_Bs_session()
    {
        var northside = await _api.StartAsync(TestApi.Northside);
        var harbour = await _api.StartAsync(TestApi.Harbour);

        var (status, _) = await _api.SendAsync(harbour.SessionId, northside.Token, "add this to the other conversation");

        status.ShouldBe(HttpStatusCode.Forbidden);
        _api.Analyzer.Requests.ShouldBeEmpty();
        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_turns WHERE session_id = @id", ("id", harbour.SessionId))).ShouldBe(2);
    }

    [Fact]
    public async Task A_validly_signed_token_pairing_shop_A_with_shop_Bs_session_finds_nothing()
    {
        // As if a bug issued a token for the wrong pair: the session lookup runs as the token's
        // tenant, so B's session doesn't exist for it.
        var harbour = await _api.StartAsync(TestApi.Harbour);
        var forged = new SessionTokenService(TestApi.Keys, TimeProvider.System)
            .Issue(new TenantContext(TenantId.Parse(TestApi.Northside.TenantId)), harbour.SessionId);

        using var read = await _api.GetAsync(harbour.SessionId, forged.Token);
        var (write, _) = await _api.SendAsync(harbour.SessionId, forged.Token, "hello");

        read.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        write.ShouldBe(HttpStatusCode.Forbidden);
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4003 && entry.Message.Contains("UnknownSession"));
    }

    [Fact]
    public async Task Shop_As_own_token_cant_be_used_from_shop_Bs_site()
    {
        var northside = await _api.StartAsync(TestApi.Northside);

        using var response = await _api.GetAsync(northside.SessionId, northside.Token, TestApi.Harbour.Origin);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4003 && entry.Message.Contains("OriginNotAllowed"));
    }

    [Theory]
    [InlineData("https://www.attacker.example.com")]
    [InlineData("https://www.harbourbikes.example.com")]
    [InlineData("http://www.northside.example.com")]
    [InlineData("https://www.northside.example.com.attacker.example.net")]
    [InlineData("http://localhost:5173")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task A_chat_cant_start_from_an_origin_not_on_the_shops_allowlist(string? origin)
    {
        var before = await db.CountAsOwnerAsync("SELECT count(*) FROM chat_sessions");

        using var response = await _api.StartResponseAsync(TestApi.Northside.Key, origin);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        response.Headers.Contains("Location").ShouldBeFalse();
        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_sessions")).ShouldBe(before);
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4001);
    }

    [Fact]
    public async Task A_client_naming_another_tenant_in_the_body_query_or_headers_still_gets_the_key_owners_tenant()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/sessions?tenantId=shop-harbour")
        {
            Content = JsonContent.Create(new { publicKey = TestApi.Northside.Key, tenantId = "shop-harbour" }),
        };
        request.Headers.Add("Origin", TestApi.Northside.Origin);
        request.Headers.Add("X-Tenant-Id", "shop-harbour");

        using var response = await _api.Client.SendAsync(request, Ct);
        var session = (await response.Content.ReadFromJsonAsync<StartSessionResponse>(Ct))!;

        session.ShopName.ShouldBe("Northside Cycles");
        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_sessions WHERE id = @id AND tenant_id = 'shop-northside'", ("id", session.SessionId))).ShouldBe(1);
    }
}
