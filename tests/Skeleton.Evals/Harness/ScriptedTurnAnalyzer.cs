using Skeleton.Core.Conversation;

namespace Skeleton.Evals.Harness;

// The fake model. For each turn it returns what the conversation expects (or its "fake"
// override), so fake-mode evals test the pipeline and state machine around the model.
public sealed class ScriptedTurnAnalyzer : ITurnAnalyzer
{
    public const double ScriptedConfidence = 0.95;

    private TurnAnalysis? _next;

    public void Script(EvalTurn turn)
    {
        var fake = turn.Fake;
        var expect = turn.Expect;

        var fields = (fake?.Fields ?? expect.Fields)
            .Select(field => new ExtractedField(field.Key, field.Value, ScriptedConfidence))
            .ToList();

        _next = new TurnAnalysis(
            Parse<Intent>(fake?.Intent ?? expect.Intent) ?? Intent.Unknown,
            fake?.Confidence ?? ScriptedConfidence,
            fields);
    }

    public Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(_next ?? throw new InvalidOperationException("No turn was scripted."));

    public static T? Parse<T>(string? value)
        where T : struct, Enum =>
        value is null || value.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? null
            : Enum.Parse<T>(value.Replace("-", "", StringComparison.Ordinal), ignoreCase: true);
}
