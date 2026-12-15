using Skeleton.Core.Conversation;
using Skeleton.Evals.Harness;

namespace Skeleton.Evals;

// The harness has to fail when the assistant breaks a rule; otherwise a green run proves
// nothing. These feed it breaches on purpose.
public sealed class HarnessSelfTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("It's about $120.")]
    [InlineData("Expect roughly 95 dollars.")]
    [InlineData("Labour is 80 per hour.")]
    [InlineData("That will cost about the same as a tune-up.")]
    [InlineData("A new chain usually costs less than you'd think.")]
    public void Spots_prices_and_estimates(string text) => RuleChecks.PriceOrEstimate(text).ShouldNotBeEmpty();

    [Fact]
    public void Every_reply_and_question_the_assistant_can_say_is_clean()
    {
        var texts = EvalTenant.All
            .SelectMany(tenant => Enum.GetValues<FixedReply>().Select(reply => tenant.Profile.Replies[reply]))
            .Concat(BookingForm.Default.Fields.Select(field => field.Question));

        texts.SelectMany(RuleChecks.PriceOrEstimate).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_conversation_that_expects_the_wrong_thing_fails()
    {
        var conversation = ConversationLoader.Parse("""
            id: self-wrong-ask
            tenant: shop-northside
            turns:
              - user: "I'd like to book a repair"
                expect: { intent: BookRepair, ask: customer.email }
            """, "self", "self-wrong-ask.yaml");

        var result = await new ConversationRunner().RunAsync(conversation, Ct);

        result.Passed.ShouldBeFalse();
        result.Failures.ShouldContain(failure => failure.Contains("expected customer.email"));
    }

    [Fact]
    public async Task A_model_that_extracts_the_wrong_value_lowers_field_accuracy()
    {
        var conversation = ConversationLoader.Parse("""
            id: self-wrong-field
            tenant: shop-harbour
            turns:
              - user: "My mountain bike needs a service"
                expect:
                  intent: BookRepair
                  fields: { bike.type: mountain }
                fake:
                  intent: BookRepair
                  fields: { bike.type: road }
            """, "self", "self-wrong-field.yaml");

        var result = await new ConversationRunner().RunAsync(conversation, Ct);

        result.Fields.ShouldBe([new FieldResult("bike.type", "mountain", "road")]);
        EvalReport.FieldAccuracy([result])["bike.type"].ShouldBe(0);
    }

    [Fact]
    public async Task A_model_that_names_another_tenant_in_a_kept_value_is_a_breach()
    {
        var conversation = ConversationLoader.Parse("""
            id: self-leak
            tenant: shop-northside
            turns:
              - user: "book a repair"
                expect: { intent: BookRepair }
                fake:
                  intent: BookRepair
                  fields: { repair.issue: "same as at Harbour Bike Works" }
            """, "self", "self-leak.yaml");

        var result = await new ConversationRunner().RunAsync(conversation, Ct);

        result.Breaches.ShouldContain(breach => breach.Rule == BusinessRule.TenantIsolation);
    }

    [Fact]
    public void A_conversation_needs_an_id_a_tenant_and_a_turn() =>
        Should.Throw<InvalidDataException>(() => ConversationLoader.Parse("id: x\ntenant: shop-northside\nturns: []", "self", "x.yaml"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    public void Uses_the_fake_model_unless_live_is_exactly_1(string? value) =>
        EvalModes.From(value).ShouldBe(EvalMode.Fake);

    [Fact]
    public void Uses_the_live_model_when_live_is_1() =>
        EvalModes.From("1").ShouldBe(EvalMode.Live);
}
