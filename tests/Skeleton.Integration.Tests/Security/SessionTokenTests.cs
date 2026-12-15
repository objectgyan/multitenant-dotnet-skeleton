using System.Security.Cryptography;
using System.Text;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Skeleton.Integration.Tests.Security;

public sealed class SessionTokenTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));

    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 11, 22, 0, 0, TimeSpan.Zero));
    private readonly SessionTokenService _tokens;

    public SessionTokenTests() => _tokens = new SessionTokenService(new SessionSigningKeys("k1", new Dictionary<string, byte[]> { ["k1"] = Key }), _clock);

    [Fact]
    public async Task Carries_the_tenant_and_session_with_a_key_id_and_30_minute_expiry()
    {
        var sessionId = Guid.NewGuid();

        var issued = _tokens.Issue(Northside, sessionId);

        issued.ExpiresAt.ShouldBe(_clock.Now + TimeSpan.FromMinutes(30));
        var jwt = new JsonWebToken(issued.Token);
        jwt.Kid.ShouldBe("k1");
        jwt.Alg.ShouldBe("HS256");
        jwt.Audiences.ShouldBe(["skeleton-chat"]);
        jwt.GetClaim("tid").Value.ShouldBe("shop-northside");
        jwt.GetClaim("sid").Value.ShouldBe(sessionId.ToString("D"));

        var check = await _tokens.ValidateAsync(issued.Token);
        check.IsValid.ShouldBeTrue();
        check.TenantId.ShouldBe(Northside.TenantId);
        check.SessionId.ShouldBe(sessionId);
    }

    [Fact]
    public async Task Expires_after_30_minutes()
    {
        var token = _tokens.Issue(Northside, Guid.NewGuid()).Token;

        _clock.Advance(TimeSpan.FromMinutes(30));
        (await _tokens.ValidateAsync(token)).IsValid.ShouldBeTrue();

        _clock.Advance(TimeSpan.FromMinutes(1));
        (await _tokens.ValidateAsync(token)).Problem.ShouldBe(SessionTokenProblem.Expired);
    }

    [Fact]
    public async Task Refuses_a_token_for_another_audience()
    {
        var token = Sign(new SecurityTokenDescriptor
        {
            Issuer = "skeleton",
            Audience = "some-other-api",
            Expires = (_clock.Now + TimeSpan.FromMinutes(5)).UtcDateTime,
            Claims = new Dictionary<string, object> { ["tid"] = "shop-northside", ["sid"] = Guid.NewGuid().ToString() },
        });

        (await _tokens.ValidateAsync(token)).Problem.ShouldBe(SessionTokenProblem.WrongAudience);
    }

    [Fact]
    public async Task Refuses_an_unsigned_token()
    {
        static string Part(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var token = $"{Part("""{"alg":"none","typ":"JWT"}""")}.{Part("""{"aud":"skeleton-chat","iss":"skeleton","tid":"shop-northside","sid":"6f1d2f0e-0000-4000-8000-000000000001","exp":4102444800}""")}.";

        (await _tokens.ValidateAsync(token)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task Refuses_a_token_signed_with_a_key_it_doesnt_have()
    {
        var stranger = new SessionTokenService(SessionSigningKeys.Ephemeral(), _clock);

        (await _tokens.ValidateAsync(stranger.Issue(Northside, Guid.NewGuid()).Token)).Problem.ShouldBe(SessionTokenProblem.UnknownKey);
    }

    [Fact]
    public async Task Refuses_a_token_without_tenant_or_session()
    {
        var token = Sign(new SecurityTokenDescriptor
        {
            Issuer = "skeleton",
            Audience = "skeleton-chat",
            Expires = (_clock.Now + TimeSpan.FromMinutes(5)).UtcDateTime,
            Claims = new Dictionary<string, object> { ["tid"] = "SHOP NORTH" },
        });

        (await _tokens.ValidateAsync(token)).Problem.ShouldBe(SessionTokenProblem.MissingClaims);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("a.b.c")]
    public async Task Refuses_garbage(string token) =>
        (await _tokens.ValidateAsync(token)).IsValid.ShouldBeFalse();

    [Fact]
    public void Keys_must_be_at_least_32_bytes_and_include_the_current_one()
    {
        Should.Throw<ArgumentException>(() => new SessionSigningKeys("k1", new Dictionary<string, byte[]> { ["k1"] = new byte[16] }));
        Should.Throw<ArgumentException>(() => new SessionSigningKeys("k2", new Dictionary<string, byte[]> { ["k1"] = Key }));
    }

    private string Sign(SecurityTokenDescriptor descriptor)
    {
        descriptor.SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Key) { KeyId = "k1" }, SecurityAlgorithms.HmacSha256);
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }
}
