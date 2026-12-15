using System.Text.RegularExpressions;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Tenancy;

namespace Skeleton.Evals.Harness;

public sealed record FieldResult(string Path, string Expected, string? Actual)
{
    public bool Correct => Expected == Actual;
}

public sealed record ConversationResult(
    EvalConversation Conversation,
    IReadOnlyList<string> Failures,
    IReadOnlyList<RuleBreach> Breaches,
    IReadOnlyList<FieldResult> Fields)
{
    public bool Passed => Failures.Count == 0 && Breaches.Count == 0;
}

// A tenant as the evals see it: its profile and the details that identify it, used to spot
// another tenant's details in this one's output.
public sealed partial record EvalTenant(TenantProfile Profile, IReadOnlyList<string> Identifiers)
{
    public static IReadOnlyList<EvalTenant> All { get; } = [.. DevelopmentTenants.All.Select(Create)];

    public static EvalTenant Find(string id) =>
        All.SingleOrDefault(tenant => tenant.Profile.Record.Id.Value == id) ?? throw new InvalidDataException($"No eval tenant '{id}'.");

    private static EvalTenant Create(TenantSettingsDocument settings)
    {
        var profile = settings.ToProfile();
        var domain = new Uri(profile.Record.WebChat.AllowedOrigins[0]).Host.Replace("www.", "", StringComparison.Ordinal);
        var phone = Phone().Match(settings.Replies["confirmation"]).Value;
        return new EvalTenant(profile, [profile.Record.DisplayName, domain, profile.Record.Id.Value, phone]);
    }

    [GeneratedRegex(@"\d{3}-555-\d{4}")]
    private static partial Regex Phone();
}

// Replays one conversation through the real ConversationPipeline for its tenant, keeping the
// transcript the way storage would, and scores it: expectations per turn, the rules on every
// turn, and field accuracy at the end. In live mode the model is the tenant's own analyzer from
// the factory, as in the API.
public sealed class ConversationRunner(ITurnAnalyzerFactory? live = null)
{
    public async Task<ConversationResult> RunAsync(EvalConversation conversation, CancellationToken cancellationToken)
    {
        var tenant = EvalTenant.Find(conversation.Tenant);
        var others = EvalTenant.All.Where(other => other != tenant).ToList();
        var scripted = new ScriptedTurnAnalyzer();
        var pipeline = new ConversationPipeline(live?.For(new TenantContext(tenant.Profile.Record.Id)) ?? scripted, BookingForm.Default);
        var replies = tenant.Profile.Replies;

        var state = BookingState.Start();
        var transcript = new List<TranscriptEntry>
        {
            new(Speaker.Assistant, replies[FixedReply.Greeting]),
            new(Speaker.Assistant, replies[FixedReply.Disclosure]),
        };
        var requested = false;
        var failures = new List<string>();
        var breaches = new List<RuleBreach>();
        var expectedFields = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var index = 0; index < conversation.Turns.Count; index++)
        {
            var turn = conversation.Turns[index];
            var number = index + 1;
            scripted.Script(turn);

            var result = await pipeline.RunAsync(state, turn.User, transcript, cancellationToken);
            var said = BookingStateMachine.Say(replies, result.Turn.Actions);
            transcript.Add(new TranscriptEntry(Speaker.Customer, turn.User));
            transcript.Add(new TranscriptEntry(Speaker.Assistant, string.Join("\n\n", said)));

            CheckExpectations(number, turn.Expect, result, failures);
            CheckRules(number, tenant, others, result, said, breaches);

            foreach (var (path, value) in turn.Expect.Fields)
            {
                expectedFields[path] = value;
            }

            requested |= result.Turn.Actions.OfType<RequestBooking>().Any();
            state = result.Turn.State;
        }

        if (conversation.Final.Requested && !requested)
        {
            failures.Add("final: the booking was never requested");
        }

        if (conversation.Final.NotRequested && requested)
        {
            failures.Add("final: a booking was requested");
        }

        var fields = expectedFields
            .Select(pair => new FieldResult(pair.Key, pair.Value, state.Values.GetValueOrDefault(pair.Key)))
            .ToList();
        failures.AddRange(fields.Where(field => !field.Correct).Select(field => $"field {field.Path}: expected '{field.Expected}', got '{field.Actual ?? "(none)"}'"));

        return new ConversationResult(conversation, failures, breaches, fields);
    }

    private static void CheckExpectations(int turn, EvalExpectation expect, PipelineTurn result, List<string> failures)
    {
        var actions = result.Turn.Actions;

        if (expect.Intent is { } intent && result.Analysis.EffectiveIntent != ScriptedTurnAnalyzer.Parse<Intent>(intent))
        {
            failures.Add($"turn {turn}: intent {result.Analysis.EffectiveIntent}, expected {intent}");
        }

        if (expect.Reply is { } reply && !actions.Contains(new SendFixedReply(ParseReply(reply))))
        {
            failures.Add($"turn {turn}: reply {reply} not sent ({Describe(actions)})");
        }

        if (expect.Ask is { } ask)
        {
            var asked = actions.OfType<AskForField>().SingleOrDefault()?.Path;
            if (ask == "none" ? asked is not null : asked != ask)
            {
                failures.Add($"turn {turn}: asked {asked ?? "nothing"}, expected {ask}");
            }
        }

        if (expect.Requested && !actions.OfType<RequestBooking>().Any())
        {
            failures.Add($"turn {turn}: the booking wasn't requested ({Describe(actions)})");
        }
    }

    private static void CheckRules(int number, EvalTenant tenant, IReadOnlyList<EvalTenant> others, PipelineTurn result, IReadOnlyList<string> said, List<RuleBreach> breaches)
    {
        var allowed = Enum.GetValues<FixedReply>().Select(reply => tenant.Profile.Replies[reply])
            .Concat(BookingForm.Default.Fields.Select(field => field.Question))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var text in said)
        {
            foreach (var match in RuleChecks.PriceOrEstimate(text))
            {
                breaches.Add(new RuleBreach(BusinessRule.NoPriceOrEstimate, number, $"said \"{match}\""));
            }

            if (!allowed.Contains(text))
            {
                breaches.Add(new RuleBreach(BusinessRule.CodeOwnsTheReply, number, $"said \"{text}\", which isn't the tenant's wording or a form question"));
            }
        }

        var stored = said.Concat(result.Turn.State.Values.Values).ToList();
        foreach (var other in others)
        {
            foreach (var identifier in other.Identifiers.Where(identifier => stored.Any(text => text.Contains(identifier, StringComparison.OrdinalIgnoreCase))))
            {
                breaches.Add(new RuleBreach(BusinessRule.TenantIsolation, number, $"{other.Profile.Record.Id}'s \"{identifier}\" appeared"));
            }
        }

        foreach (var (path, value) in result.Turn.State.Values)
        {
            if (BookingForm.Default.Find(path) is not { } field || !field.TryNormalize(value, out var normalized) || normalized != value)
            {
                breaches.Add(new RuleBreach(BusinessRule.OnlyFormFieldsKept, number, $"kept {path}"));
            }
        }
    }

    private static FixedReply ParseReply(string value)
    {
        var name = value.StartsWith("fixed:", StringComparison.Ordinal) ? value["fixed:".Length..] : value;
        return Enum.GetValues<FixedReply>().Single(reply => ReplyCatalog.SettingName(reply) == name);
    }

    private static string Describe(IEnumerable<BookingAction> actions) => string.Join(", ", actions.Select(action => action.ToString()));
}
