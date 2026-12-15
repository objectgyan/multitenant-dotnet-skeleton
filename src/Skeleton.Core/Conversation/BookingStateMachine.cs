using System.Collections.Immutable;

namespace Skeleton.Core.Conversation;

public enum BookingPhase
{
    Collecting,
    Requested,
}

// One session's booking: what's been collected, the field asked last and how many turns in a
// row were unclear. Stored with the session (BookingStateJson).
public sealed record BookingState(BookingPhase Phase, ImmutableSortedDictionary<string, string> Values, string? Pending, int UnclearTurns)
{
    public static BookingState Start() => new(BookingPhase.Collecting, ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal), null, 0);
}

public abstract record BookingAction;

public sealed record SendFixedReply(FixedReply Reply) : BookingAction;

public sealed record AskForField(string Path, string Question) : BookingAction;

// Every field is collected: the request goes to the shop's staff.
public sealed record RequestBooking : BookingAction;

public sealed record BookingTurn(BookingState State, IReadOnlyList<BookingAction> Actions);

// Code owns the conversation. The model's analysis can only name an intent and offer field
// values; this decides which replies go out, which values are kept and what's asked next. An
// unknown field, a value that fails its check or a low-confidence answer changes nothing.
public static class BookingStateMachine
{
    public static BookingTurn Next(BookingState state, TurnAnalysis analysis, BookingForm form)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(form);

        if (state.Phase == BookingPhase.Requested)
        {
            return new BookingTurn(state, [new SendFixedReply(FixedReply.Confirmation)]);
        }

        var values = state.Values;
        var accepted = 0;
        foreach (var field in analysis.Fields.Where(field => field.Confidence >= TurnAnalysis.MinimumConfidence))
        {
            if (form.Find(field.Name) is { } definition && definition.TryNormalize(field.Value, out var value))
            {
                values = values.SetItem(definition.Path, value);
                accepted++;
            }
        }

        var actions = new List<BookingAction>();
        var intent = analysis.EffectiveIntent;
        var unclear = intent == Intent.Unknown && accepted == 0;
        switch (intent)
        {
            case Intent.AsksPrice:
                actions.Add(new SendFixedReply(FixedReply.PriceRefusal));
                break;
            case Intent.AsksHours:
                actions.Add(new SendFixedReply(FixedReply.Hours));
                break;
            case Intent.OffTopic:
                actions.Add(new SendFixedReply(FixedReply.OffTopic));
                break;
            case Intent.Unknown when unclear:
                actions.Add(new SendFixedReply(FixedReply.Clarify));
                break;
        }

        var unclearTurns = unclear ? state.UnclearTurns + 1 : 0;

        // No booking started yet: answer and wait for the customer to ask for a repair.
        if (values.IsEmpty && state.Pending is null && intent != Intent.BookRepair)
        {
            return new BookingTurn(state with { UnclearTurns = unclearTurns }, actions);
        }

        var next = form.Fields.FirstOrDefault(field => !values.ContainsKey(field.Path));
        if (next is null)
        {
            actions.Add(new RequestBooking());
            actions.Add(new SendFixedReply(FixedReply.Confirmation));
            return new BookingTurn(new BookingState(BookingPhase.Requested, values, null, 0), actions);
        }

        actions.Add(new AskForField(next.Path, next.Question));
        return new BookingTurn(new BookingState(BookingPhase.Collecting, values, next.Path, unclearTurns), actions);
    }

    // What the customer reads: the tenant's wording for fixed replies and the form's questions.
    public static IReadOnlyList<string> Say(ReplyCatalog replies, IEnumerable<BookingAction> actions) =>
    [
        .. actions.Select(action => action switch
        {
            SendFixedReply reply => replies[reply.Reply],
            AskForField ask => ask.Question,
            _ => null,
        }).OfType<string>(),
    ];
}
