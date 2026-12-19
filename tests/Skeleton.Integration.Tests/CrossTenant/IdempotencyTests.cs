using System.Net;
using System.Net.Http.Json;
using Skeleton.Api.Chat;
using Skeleton.Core.Conversation;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite, idempotency keys (README checkpoint 15), through the real API. Keys are
// unique per tenant: the same key from two shops is two results, and neither shop can tell the
// other used it. Within one shop, a key sent again with the same message replays the first reply;
// with a different message, or for another session, it gets 422, never someone else's result.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class IdempotencyTests(TenantDatabaseFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_shops_using_the_same_key_each_get_their_own_reply()
    {
        using var api = new TestApi(db);
        var key = NewKey();
        var northside = await api.StartAsync(TestApi.Northside);
        var harbour = await api.StartAsync(TestApi.Harbour);
        api.Analyzer.Answer(new TurnAnalysis(Intent.AsksHours, 0.9, []), new TurnAnalysis(Intent.AsksHours, 0.9, []));

        var (northsideStatus, northsideReply) = await SendAsync(api, northside, "When are you open?", key);
        var (harbourStatus, harbourReply) = await SendAsync(api, harbour, "When are you open?", key);

        northsideStatus.ShouldBe(HttpStatusCode.OK);
        harbourStatus.ShouldBe(HttpStatusCode.OK);
        northsideReply!.Reply.ShouldContain("Monday to Friday");
        harbourReply!.Reply.ShouldContain("Tuesday to Saturday");
        harbourReply.Reply.ShouldNotContain("Monday to Friday");
        api.Analyzer.Requests.Count.ShouldBe(2, "Harbour's request is its own, not a replay of Northside's");

        (await db.CountAsOwnerAsync("SELECT count(*) FROM idempotency_keys WHERE key = @key", ("key", key))).ShouldBe(2);
    }

    [Fact]
    public async Task The_same_key_and_message_again_replays_the_first_reply_without_calling_the_model()
    {
        using var api = new TestApi(db);
        var key = NewKey();
        var session = await api.StartAsync(TestApi.Northside);
        api.Analyzer.Answer(new TurnAnalysis(Intent.AsksHours, 0.9, []));

        var (_, first) = await SendAsync(api, session, "When are you open?", key);
        using var again = await api.SendResponseAsync(session.SessionId, session.Token, "When are you open?", idempotencyKey: key);

        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        again.Headers.GetValues("Idempotent-Replayed").ShouldBe(["true"]);
        var replayed = (await again.Content.ReadFromJsonAsync<SendMessageResponse>(Ct))!;
        replayed.Reply.ShouldBe(first!.Reply);
        replayed.Token.ShouldNotBeNullOrEmpty();
        api.Analyzer.Requests.Count.ShouldBe(1);

        // The message is in the transcript once.
        using var view = await api.GetAsync(session.SessionId, session.Token);
        (await view.Content.ReadFromJsonAsync<SessionResponse>(Ct))!.Turns.Count(turn => turn.Text == "When are you open?").ShouldBe(1);
    }

    [Fact]
    public async Task The_same_key_with_another_message_or_session_gets_422()
    {
        using var api = new TestApi(db);
        var key = NewKey();
        var session = await api.StartAsync(TestApi.Northside);
        var other = await api.StartAsync(TestApi.Northside);

        (await SendAsync(api, session, "I'd like to book a repair", key)).Status.ShouldBe(HttpStatusCode.OK);

        using var otherText = await api.SendResponseAsync(session.SessionId, session.Token, "Something else entirely", idempotencyKey: key);
        using var otherSession = await api.SendResponseAsync(other.SessionId, other.Token, "I'd like to book a repair", idempotencyKey: key);

        foreach (var response in new[] { otherText, otherSession })
        {
            response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain("book a repair", Case.Insensitive);
        }

        api.Logs.Security.Count(entry => entry.EventId.Id == 4008).ShouldBe(2);
        api.Logs.Events.ShouldAllBe(entry => !entry.Message.Contains(key, StringComparison.Ordinal), "the key itself is never logged");
    }

    [Fact]
    public async Task A_refused_message_frees_its_key_for_the_retry()
    {
        var model = new ScriptedChatClient(5_000);
        using var api = new TestApi(db, new TestApiOptions { Model = model, DefaultTokensPerMinute = 10_000, Start = new DateTimeOffset(2033, 5, 1, 9, 0, 5, TimeSpan.Zero) });
        var session = await api.StartAsync(TestApi.Northside);
        for (var turn = 0; turn < 2; turn++)
        {
            (await api.SendAsync(session.SessionId, session.Token, $"Message {turn}")).Status.ShouldBe(HttpStatusCode.OK);
        }

        var key = NewKey();
        (await SendAsync(api, session, "The retried message", key)).Status.ShouldBe(HttpStatusCode.TooManyRequests);
        (await db.CountAsOwnerAsync("SELECT count(*) FROM idempotency_keys WHERE key = @key", ("key", key))).ShouldBe(0);

        api.Clock.Advance(TimeSpan.FromMinutes(2));
        (await SendAsync(api, session, "The retried message", key)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_key_can_be_used_for_something_new_once_it_expires()
    {
        using var api = new TestApi(db);
        var key = NewKey();
        var session = await api.StartAsync(TestApi.Harbour);

        (await SendAsync(api, session, "I'd like to book a repair", key)).Status.ShouldBe(HttpStatusCode.OK);
        api.Clock.Advance(TimeSpan.FromHours(25));
        var renewed = await api.StartAsync(TestApi.Harbour);

        (await SendAsync(api, renewed, "A different message a day later", key)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    [InlineData("tenant/shop-harbour")]
    public async Task A_malformed_key_is_refused(string key)
    {
        using var api = new TestApi(db);
        var session = await api.StartAsync(TestApi.Northside);

        (await SendAsync(api, session, "I'd like to book a repair", key)).Status.ShouldBe(HttpStatusCode.BadRequest);
        api.Analyzer.Requests.ShouldBeEmpty();
    }

    private static string NewKey() => "order-" + Guid.NewGuid().ToString("N");

    private static async Task<(HttpStatusCode Status, SendMessageResponse? Body)> SendAsync(TestApi api, StartSessionResponse session, string text, string key)
    {
        using var response = await api.SendResponseAsync(session.SessionId, session.Token, text, idempotencyKey: key);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SendMessageResponse>(Ct) : null);
    }
}
