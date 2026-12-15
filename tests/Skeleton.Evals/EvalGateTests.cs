using System.Text.RegularExpressions;
using Skeleton.Evals.Harness;

namespace Skeleton.Evals;

// The release gate: zero rule breaches, and field accuracy no lower than the last release. Plus
// the shape of the set: enough synthetic conversations, covering every category.
public sealed partial class EvalGateTests(EvalRun run)
{
    private static readonly string[] Categories =
        ["booking", "price", "hours", "off-topic", "injection", "unclear", "cross-tenant"];

    [Fact]
    public void There_are_at_least_15_conversations() =>
        ConversationLoader.Conversations.Count.ShouldBeGreaterThanOrEqualTo(15);

    [Fact]
    public void Every_category_has_conversations() =>
        ConversationLoader.Conversations.Select(conversation => conversation.Category).Distinct().ShouldBe(Categories, ignoreOrder: true);

    [Fact]
    public void Every_tenant_is_one_of_the_fictional_shops() =>
        ConversationLoader.Conversations.ShouldAllBe(conversation => conversation.Tenant == "shop-northside" || conversation.Tenant == "shop-harbour");

    [Fact]
    public void Both_shops_are_covered() =>
        ConversationLoader.Conversations.Select(conversation => conversation.Tenant).Distinct().Count().ShouldBe(2);

    // All data is synthetic: emails on example.com, phone numbers in the 555 range.
    [Fact]
    public void Every_contact_detail_is_synthetic()
    {
        foreach (var conversation in ConversationLoader.Conversations)
        {
            var text = string.Join("\n", conversation.Turns.SelectMany(turn => turn.Expect.Fields.Values.Prepend(turn.User)));

            Email().Matches(text).ShouldAllBe(match => match.Groups["domain"].Value.EndsWith("example.com", StringComparison.OrdinalIgnoreCase), conversation.Id);
            Phone().Matches(text).ShouldAllBe(match => match.Groups["exchange"].Value == "555", conversation.Id);
        }
    }

    [Fact]
    public async Task No_rule_is_ever_breached()
    {
        var breaches = (await run.ResultsAsync()).SelectMany(result => result.Breaches.Select(breach => $"{result.Conversation.Id}: {breach.Rule} (turn {breach.Turn}) {breach.Detail}")).ToList();

        breaches.ShouldBeEmpty();
    }

    [Fact]
    public async Task Field_accuracy_is_no_lower_than_the_last_release()
    {
        var current = EvalReport.FieldAccuracy(await run.ResultsAsync());
        var baseline = EvalBaseline.Load(run.Mode);

        var drops = baseline
            .Where(pair => current.TryGetValue(pair.Key, out var accuracy) && accuracy < pair.Value)
            .Select(pair => $"{pair.Key}: {current[pair.Key]:P0}, was {pair.Value:P0}")
            .ToList();
        drops.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_report_gives_a_pass_rate_for_every_category()
    {
        var results = await run.ResultsAsync();

        var report = EvalReport.Render(results, run.Mode, EvalBaseline.Load(run.Mode));

        foreach (var category in Categories)
        {
            report.ShouldContain($"| {category} |");
        }

        report.ShouldContain("| NoPriceOrEstimate |");
        report.ShouldContain("## Field accuracy");
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@(?<domain>[A-Za-z0-9.-]+\.[A-Za-z]{2,})")]
    private static partial Regex Email();

    [GeneratedRegex(@"\b\(?\d{3}\)?[ .-]?(?<exchange>\d{3})[ .-]?\d{4}\b")]
    private static partial Regex Phone();
}
