using System.Net;
using System.Net.Http.Json;
using Skeleton.Api.Chat;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.Integration.Tests.Api;

// The web chat API end to end, on Postgres as the app role.
[Collection(TenantDatabaseCollection.Name)]
public sealed class ChatSessionTests(TenantDatabaseFixture db) : IDisposable
{
    private readonly TestApi _api = new(db);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task A_booking_is_collected_turn_by_turn_in_the_shops_wording()
    {
        var session = await _api.StartAsync(TestApi.Harbour);
        session.ShopName.ShouldBe("Harbour Bike Works");
        session.Greeting.ShouldContain("welcome to Harbour Bike Works");

        _api.Analyzer.Answer(
            Analysis(Intent.BookRepair, (BookingForm.BikeType, "e-bike"), (BookingForm.Issue, "the motor cuts out")),
            Analysis(Intent.AsksPrice),
            Analysis(Intent.BookRepair, (BookingForm.PreferredDay, "Friday")),
            Analysis(Intent.BookRepair, (BookingForm.Name, "Robin Example"), (BookingForm.Email, "robin@example.com")));

        var token = session.Token;
        var replies = new List<SendMessageResponse>();
        foreach (var text in new[] { "My e-bike motor cuts out", "How much will that be?", "Friday", "Robin Example, robin@example.com" })
        {
            var (status, body) = await _api.SendAsync(session.SessionId, token, text);
            status.ShouldBe(HttpStatusCode.OK);
            replies.Add(body!);
            token = body!.Token;
        }

        replies[0].Reply.ShouldBe(BookingForm.Default.Find(BookingForm.PreferredDay)!.Question);
        replies[1].Reply.ShouldStartWith("A mechanic will give you a price");
        replies[2].Reply.ShouldBe(BookingForm.Default.Find(BookingForm.Name)!.Question);
        replies[3].Reply.ShouldContain("902-555-0188");
        replies[3].State.ShouldBe("requested");

        using var view = await _api.GetAsync(session.SessionId, token);
        var transcript = (await view.Content.ReadFromJsonAsync<SessionResponse>(Ct))!;
        transcript.State.ShouldBe("requested");
        transcript.Turns.Count.ShouldBe(10);
        transcript.Turns[2].ShouldBe(new SessionTurn("customer", "My e-bike motor cuts out"));
    }

    [Fact]
    public async Task A_get_changes_nothing()
    {
        var session = await _api.StartAsync(TestApi.Northside);

        using var first = await _api.GetAsync(session.SessionId, session.Token);
        using var second = await _api.GetAsync(session.SessionId, session.Token);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        _api.Analyzer.Requests.ShouldBeEmpty();
        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_turns WHERE session_id = @id", ("id", session.SessionId))).ShouldBe(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-token")]
    public async Task A_session_request_without_a_valid_token_is_unauthorized(string? token)
    {
        var session = await _api.StartAsync(TestApi.Northside);

        using var response = await _api.GetAsync(session.SessionId, token);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4002);
    }

    [Fact]
    public async Task A_token_from_the_previous_key_still_works_after_rotation()
    {
        var session = await _api.StartAsync(TestApi.Northside);
        var previous = new Skeleton.Infrastructure.Security.SessionTokenService(
            new Skeleton.Infrastructure.Security.SessionSigningKeys("key-1", new Dictionary<string, byte[]> { ["key-1"] = TestApi.PreviousKey }),
            TimeProvider.System).Issue(new TenantContext(TenantId.Parse(TestApi.Northside.TenantId)), session.SessionId);

        using var response = await _api.GetAsync(session.SessionId, previous.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_session_past_its_maximum_age_is_refused_however_fresh_the_token()
    {
        var session = await _api.StartAsync(TestApi.Northside);
        _api.Clock.Advance(ChatSession.MaxAge + TimeSpan.FromMinutes(1));
        var fresh = new Skeleton.Infrastructure.Security.SessionTokenService(TestApi.Keys, _api.Clock)
            .Issue(new TenantContext(TenantId.Parse(TestApi.Northside.TenantId)), session.SessionId);

        using var response = await _api.GetAsync(session.SessionId, fresh.Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4004);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_message_is_a_bad_request(string text)
    {
        var session = await _api.StartAsync(TestApi.Northside);

        (await _api.SendAsync(session.SessionId, session.Token, text)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_message_over_the_limit_is_a_bad_request()
    {
        var session = await _api.StartAsync(TestApi.Northside);

        (await _api.SendAsync(session.SessionId, session.Token, new string('x', ConversationPipeline.MaxMessageLength + 1))).Status.ShouldBe(HttpStatusCode.BadRequest);
        _api.Analyzer.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Security_events_carry_no_message_text_or_tokens()
    {
        var northside = await _api.StartAsync(TestApi.Northside);
        var harbour = await _api.StartAsync(TestApi.Harbour);

        await _api.SendAsync(harbour.SessionId, northside.Token, "Robin Example 613-555-0147");

        var logged = string.Join("\n", _api.Logs.Events.Select(entry => entry.Message));
        logged.ShouldNotContain("Robin");
        logged.ShouldNotContain("555-0147");
        logged.ShouldNotContain(northside.Token);
        logged.ShouldNotContain(TestApi.Northside.Key);
    }

    private static TurnAnalysis Analysis(Intent intent, params (string Name, string Value)[] fields) =>
        new(intent, 0.95, [.. fields.Select(field => new ExtractedField(field.Name, field.Value, 0.95))]);
}
