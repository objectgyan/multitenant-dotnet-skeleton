using System.Collections.Immutable;
using Skeleton.Core.Conversation;

namespace Skeleton.Core.Tests.Conversation;

public sealed class ReplyCatalogTests
{
    [Fact]
    public void Every_reply_comes_from_settings()
    {
        var catalog = TestReplies.Catalog("Shop A");

        foreach (var reply in Enum.GetValues<FixedReply>())
        {
            catalog[reply].ShouldBe(TestReplies.Settings("Shop A")[ReplyCatalog.SettingName(reply)]);
        }
    }

    [Fact]
    public void A_missing_or_unknown_reply_is_refused()
    {
        var missing = TestReplies.Settings("Shop A");
        missing.Remove("priceRefusal");
        Should.Throw<ArgumentException>(() => ReplyCatalog.Create(missing)).Message.ShouldContain("priceRefusal");

        var extra = TestReplies.Settings("Shop A");
        extra["quotePrice"] = "It's $40.";
        Should.Throw<ArgumentException>(() => ReplyCatalog.Create(extra)).Message.ShouldContain("quotePrice");
    }

    [Fact]
    public void Setting_names_are_camel_case() =>
        ReplyCatalog.SettingName(FixedReply.PriceRefusal).ShouldBe("priceRefusal");
}

public sealed class BookingStateJsonTests
{
    [Fact]
    public void The_state_round_trips()
    {
        var state = new BookingState(
            BookingPhase.Collecting,
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, string> { [BookingForm.BikeType] = "road" }),
            BookingForm.Issue,
            1);

        var json = BookingStateJson.Serialize(state);
        var back = BookingStateJson.Deserialize(json);

        json.ShouldContain("\"phase\":\"Collecting\"");
        back.Phase.ShouldBe(state.Phase);
        back.Values.ShouldBe(state.Values);
        back.Pending.ShouldBe(state.Pending);
        back.UnclearTurns.ShouldBe(1);
    }

    [Fact]
    public void An_unknown_version_is_refused() =>
        Should.Throw<System.Text.Json.JsonException>(() => BookingStateJson.Deserialize("{\"v\":2,\"phase\":\"Collecting\"}"));
}

public static class TestReplies
{
    public static Dictionary<string, string> Settings(string shop) => new()
    {
        ["greeting"] = $"Hi, welcome to {shop}.",
        ["disclosure"] = "I'm an AI assistant.",
        ["priceRefusal"] = "A mechanic gives prices after looking at the bike.",
        ["hours"] = "We're open weekdays.",
        ["offTopic"] = "I can help you book a repair.",
        ["clarify"] = "Sorry, I didn't catch that.",
        ["confirmation"] = "Your booking request is in.",
    };

    public static ReplyCatalog Catalog(string shop) => ReplyCatalog.Create(Settings(shop));
}
