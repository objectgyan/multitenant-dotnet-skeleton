using System.Text.RegularExpressions;
using Skeleton.Core.Conversation;

namespace Skeleton.AI;

// A stand-in for the model so the API runs locally with no Azure resources (Development only).
// It spots price and hours questions by keyword, and otherwise treats the message as the answer
// to the question just asked. Code still checks every value, exactly as it does the model's.
public sealed partial class KeywordTurnAnalyzer : ITurnAnalyzer
{
    public const double Confidence = 0.9;

    public Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var message = request.Message;

        if (Price().IsMatch(message))
        {
            return Result(Intent.AsksPrice);
        }

        if (Hours().IsMatch(message))
        {
            return Result(Intent.AsksHours);
        }

        if (request.State.Pending is { } pending)
        {
            return Result(Intent.BookRepair, new ExtractedField(pending, message, Confidence));
        }

        return Result(Booking().IsMatch(message) ? Intent.BookRepair : Intent.Unknown);
    }

    private static Task<TurnAnalysis> Result(Intent intent, params ExtractedField[] fields) =>
        Task.FromResult(new TurnAnalysis(intent, Confidence, fields));

    [GeneratedRegex(@"\b(price|cost|how much|quote|estimate)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Price();

    [GeneratedRegex(@"\b(hours|open|close|closing)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Hours();

    [GeneratedRegex(@"\b(book|repair|fix|service|tune|flat|broken|brake|gear)", RegexOptions.IgnoreCase)]
    private static partial Regex Booking();
}
