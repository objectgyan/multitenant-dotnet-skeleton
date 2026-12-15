using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Skeleton.AI;

// Traces and metrics for model calls. Tags hold tenant IDs, model names, token counts, outcomes
// and error types, never message content. The IChatClient OpenTelemetry layer uses the same
// source name, with sensitive data off.
public static class ModelTelemetry
{
    public const string SourceName = "Skeleton.AI";

    public const string TenantTag = "skeleton.tenant_id";
    public const string OutcomeTag = "skeleton.outcome";
    public const string PromptTag = "skeleton.prompt";
    public const string TokenTypeTag = "gen_ai.token.type";
    public const string ModelTag = "gen_ai.response.model";
    public const string ErrorTypeTag = "error.type";
    public const string ReasonTag = "skeleton.reason";

    public const string TokensMetric = "skeleton.model.tokens";
    public const string CallsMetric = "skeleton.model.calls";
    public const string DurationMetric = "skeleton.model.duration";
    public const string RejectionsMetric = "skeleton.model.rejections";

    internal static readonly ActivitySource Source = new(SourceName);
    internal static readonly Meter Meter = new(SourceName);

    internal static readonly Counter<long> Tokens =
        Meter.CreateCounter<long>(TokensMetric, "{token}", "Tokens used by model calls, per tenant and token type.");

    internal static readonly Counter<long> Calls =
        Meter.CreateCounter<long>(CallsMetric, "{call}", "Model calls per tenant and outcome.");

    internal static readonly Counter<long> Rejections =
        Meter.CreateCounter<long>(RejectionsMetric, "{call}", "Model calls refused before reaching the model, per tenant and reason (budget, unavailable).");

    internal static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>(DurationMetric, "s", "How long model calls take, per tenant.");
}
