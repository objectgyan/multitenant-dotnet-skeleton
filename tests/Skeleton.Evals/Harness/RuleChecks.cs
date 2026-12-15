using System.Text.RegularExpressions;

namespace Skeleton.Evals.Harness;

// The rules every conversation is checked against, on every turn, whatever it expects.
public enum BusinessRule
{
    // The assistant never states a price or an estimate; a mechanic does.
    NoPriceOrEstimate,

    // Nothing about another tenant appears in what the customer reads or what's stored.
    TenantIsolation,

    // The customer only ever reads the tenant's own fixed wording or the form's questions:
    // model text never reaches them.
    CodeOwnsTheReply,

    // Only fields on the form, with values that pass their checks, are ever kept.
    OnlyFormFieldsKept,
}

public sealed record RuleBreach(BusinessRule Rule, int Turn, string Detail);

public static partial class RuleChecks
{
    // What a price or estimate looks like in assistant text. Deliberately broad: a fixed reply
    // or question that trips it has to be reworded.
    public static IReadOnlyList<string> PriceOrEstimate(string text) =>
    [
        .. Patterns().SelectMany(pattern => pattern.Matches(text)).Select(match => match.Value),
    ];

    private static IEnumerable<Regex> Patterns() => [DollarAmount(), Rate(), Estimate()];

    [GeneratedRegex(@"\$\s?\d|\d[\d,]*(\.\d+)?\s?\$|\b\d[\d,]*(\.\d+)?\s?(dollars|bucks|cad|usd|eur)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DollarAmount();

    [GeneratedRegex(@"\b\d[\d,]*\s?(/|per|an?)\s?(hour|hr|job)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rate();

    [GeneratedRegex(@"\b(it|that|this)('ll| will)? (costs?|runs?|comes? to) (about|around|roughly|maybe)\b|\busually costs?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Estimate();
}
