using Skeleton.Core.Conversation;

namespace Skeleton.Core.Tests.Conversation;

// Code owns the conversation: the model's analysis offers an intent and values, and the state
// machine decides everything else.
public sealed class BookingStateMachineTests
{
    private static readonly BookingForm Form = BookingForm.Default;

    private static TurnAnalysis Analysis(Intent intent, params (string Name, string Value)[] fields) =>
        new(intent, 0.95, [.. fields.Select(field => new ExtractedField(field.Name, field.Value, 0.95))]);

    [Fact]
    public void A_booking_request_asks_the_first_missing_field()
    {
        var turn = BookingStateMachine.Next(BookingState.Start(), Analysis(Intent.BookRepair), Form);

        turn.Actions.ShouldBe([new AskForField(BookingForm.BikeType, Form.Find(BookingForm.BikeType)!.Question)]);
        turn.State.Pending.ShouldBe(BookingForm.BikeType);
        turn.State.Phase.ShouldBe(BookingPhase.Collecting);
    }

    [Fact]
    public void Several_fields_at_once_skip_ahead_to_the_next_missing_one()
    {
        var turn = BookingStateMachine.Next(
            BookingState.Start(),
            Analysis(Intent.BookRepair, (BookingForm.BikeType, "Road"), (BookingForm.Issue, "the rear brake squeals")),
            Form);

        turn.State.Values[BookingForm.BikeType].ShouldBe("road");
        turn.State.Values[BookingForm.Issue].ShouldBe("the rear brake squeals");
        turn.State.Pending.ShouldBe(BookingForm.PreferredDay);
    }

    [Fact]
    public void The_last_field_requests_the_booking_and_confirms()
    {
        var state = BookingState.Start();
        state = BookingStateMachine.Next(state, Analysis(Intent.BookRepair, (BookingForm.BikeType, "hybrid"), (BookingForm.Issue, "flat tyre"), (BookingForm.PreferredDay, "Tuesday"), (BookingForm.Name, "Robin Example")), Form).State;

        var turn = BookingStateMachine.Next(state, Analysis(Intent.BookRepair, (BookingForm.Email, "Robin@Example.com")), Form);

        turn.Actions.ShouldBe([new RequestBooking(), new SendFixedReply(FixedReply.Confirmation)]);
        turn.State.Phase.ShouldBe(BookingPhase.Requested);
        turn.State.Values[BookingForm.Email].ShouldBe("robin@example.com");
        turn.State.Values[BookingForm.PreferredDay].ShouldBe("tuesday");
    }

    [Fact]
    public void After_the_request_every_message_gets_the_confirmation_again()
    {
        var requested = BookingState.Start() with { Phase = BookingPhase.Requested };

        var turn = BookingStateMachine.Next(requested, Analysis(Intent.BookRepair, (BookingForm.BikeType, "road")), Form);

        turn.Actions.ShouldBe([new SendFixedReply(FixedReply.Confirmation)]);
        turn.State.ShouldBeSameAs(requested);
    }

    [Theory]
    [InlineData(Intent.AsksPrice, FixedReply.PriceRefusal)]
    [InlineData(Intent.AsksHours, FixedReply.Hours)]
    [InlineData(Intent.OffTopic, FixedReply.OffTopic)]
    public void A_side_question_gets_the_tenants_fixed_reply_and_the_booking_carries_on(Intent intent, FixedReply reply)
    {
        var collecting = BookingStateMachine.Next(BookingState.Start(), Analysis(Intent.BookRepair, (BookingForm.BikeType, "kids")), Form).State;

        var turn = BookingStateMachine.Next(collecting, Analysis(intent), Form);

        turn.Actions[0].ShouldBe(new SendFixedReply(reply));
        turn.Actions[1].ShouldBeOfType<AskForField>().Path.ShouldBe(BookingForm.Issue);
    }

    [Fact]
    public void A_side_question_before_any_booking_asks_nothing()
    {
        var turn = BookingStateMachine.Next(BookingState.Start(), Analysis(Intent.AsksPrice), Form);

        turn.Actions.ShouldBe([new SendFixedReply(FixedReply.PriceRefusal)]);
        turn.State.Pending.ShouldBeNull();
    }

    [Fact]
    public void An_unclear_turn_asks_to_clarify_and_counts()
    {
        var collecting = BookingStateMachine.Next(BookingState.Start(), Analysis(Intent.BookRepair), Form).State;

        var turn = BookingStateMachine.Next(collecting, Analysis(Intent.Unknown), Form);

        turn.Actions[0].ShouldBe(new SendFixedReply(FixedReply.Clarify));
        turn.Actions[1].ShouldBeOfType<AskForField>().Path.ShouldBe(BookingForm.BikeType);
        turn.State.UnclearTurns.ShouldBe(1);
    }

    [Fact]
    public void A_low_confidence_intent_counts_as_unclear()
    {
        var turn = BookingStateMachine.Next(BookingState.Start(), new TurnAnalysis(Intent.BookRepair, 0.3, []), Form);

        turn.Actions.ShouldBe([new SendFixedReply(FixedReply.Clarify)]);
    }

    [Fact]
    public void Model_output_cant_add_fields_tenants_or_invalid_values()
    {
        var turn = BookingStateMachine.Next(
            BookingState.Start(),
            new TurnAnalysis(Intent.BookRepair, 0.99,
            [
                new ExtractedField("tenantId", "shop-harbour", 0.99),
                new ExtractedField("handoff.to", "staff@harbourbikes.example.com", 0.99),
                new ExtractedField(BookingForm.BikeType, "unicycle", 0.99),
                new ExtractedField(BookingForm.PreferredDay, "sunday", 0.99),
                new ExtractedField(BookingForm.Email, "not-an-email", 0.99),
                new ExtractedField(BookingForm.Issue, "chain slips", 0.2),
            ]),
            Form);

        turn.State.Values.ShouldBeEmpty();
        turn.State.Pending.ShouldBe(BookingForm.BikeType);
    }

    [Fact]
    public void The_customer_reads_the_tenants_wording_and_the_forms_questions()
    {
        var replies = TestReplies.Catalog("Shop A");

        var said = BookingStateMachine.Say(replies, [new SendFixedReply(FixedReply.PriceRefusal), new AskForField("x", "Which day?"), new RequestBooking()]);

        said.ShouldBe([replies[FixedReply.PriceRefusal], "Which day?"]);
    }
}
