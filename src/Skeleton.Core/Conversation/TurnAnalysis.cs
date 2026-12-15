using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Conversation;

public enum Intent
{
    BookRepair,
    AsksPrice,
    AsksHours,
    OffTopic,
    Unknown,
}

// The only thing the model returns for a turn: an intent and the fields it extracted. Defined
// here rather than in Skeleton.AI so the state machine can take it while Core depends on
// nothing. What happens next is decided in code, never by the model.
public sealed record TurnAnalysis(Intent Intent, double Confidence, IReadOnlyList<ExtractedField> Fields)
{
    // Below this, the intent is treated as Unknown and an extracted field is ignored.
    public const double MinimumConfidence = 0.6;

    public Intent EffectiveIntent => Confidence < MinimumConfidence ? Intent.Unknown : Intent;
}

public sealed record ExtractedField(string Name, string Value, double Confidence);

// What the model sees for one turn: this session's state, its recent lines and the new message,
// with the form it fills. Nothing from another session or tenant, and no tenant ID.
public sealed record AnalysisRequest(string Message, IReadOnlyList<TranscriptEntry> History, BookingState State, BookingForm Form);

public interface ITurnAnalyzer
{
    Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken);
}

// Hands out the analyzer for one tenant. The model analyzer closes over the TenantContext, so
// every call is tagged and metered for that tenant without the tenant ever being a parameter
// the model or a request can set.
public interface ITurnAnalyzerFactory
{
    ITurnAnalyzer For(TenantContext tenant);
}

// One analyzer for every tenant: the Development keyword analyzer and the scripted fakes in
// tests, which keep nothing per tenant.
public sealed class SharedTurnAnalyzer(ITurnAnalyzer analyzer) : ITurnAnalyzerFactory
{
    public ITurnAnalyzer For(TenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return analyzer;
    }
}
