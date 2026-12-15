using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.AI;

// The model call for one turn: one GetResponseAsync<T> call at temperature 0, held to the
// TurnAnalysisOutput JSON schema. The model only classifies and extracts; code decides what
// happens next. A call that fails, or returns something that can't be read, counts as an
// unclear turn rather than breaking the conversation, and is logged and counted so an outage
// shows up. A call the tenant's budget refused is different: the customer's message wasn't
// read at all, so it goes up to the endpoint (429) instead of being answered as unclear. Logs
// carry the tenant, intent, counts and error types, never content.
public sealed partial class ChatTurnAnalyzer : ITurnAnalyzer
{
    // Enough for a message that fills every field at once; bounds the cost of a bad turn.
    public const int MaxOutputTokens = 1_000;

    private readonly IChatClient _model;
    private readonly TenantContext _tenant;
    private readonly ILogger _logger;

    public ChatTurnAnalyzer(IChatClient model, TenantContext tenant, ILogger<ChatTurnAnalyzer> logger)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(logger);

        _model = model;
        _tenant = tenant;
        _logger = logger;
    }

    public static ChatOptions Options() => new() { Temperature = 0, MaxOutputTokens = MaxOutputTokens };

    public async Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken)
    {
        var messages = TurnPrompt.Build(request);
        Activity.Current?.SetTag(ModelTelemetry.PromptTag, TurnPrompt.Version);

        ChatResponse<TurnAnalysisOutput> response;
        try
        {
            response = await _model.GetResponseAsync<TurnAnalysisOutput>(
                messages, ModelJson.Default.Options, Options(), useJsonSchemaResponseFormat: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not TenantCapacityException)
        {
            ModelCallFailed(_logger, _tenant.TenantId.Value, ModelCallException.TypeOf(exception), ModelCallException.StatusOf(exception));
            return TurnAnalysisOutput.Unusable;
        }

        if (!response.TryGetResult(out var output) || output is null)
        {
            ModelOutputUnusable(_logger, _tenant.TenantId.Value, response.FinishReason?.Value ?? "none");
            return TurnAnalysisOutput.Unusable;
        }

        var analysis = output.ToTurnAnalysis();
        TurnAnalyzed(_logger, _tenant.TenantId.Value, analysis.Intent, analysis.Fields.Count);
        return analysis;
    }

    [LoggerMessage(EventId = 6001, EventName = "TurnAnalyzed", Level = LogLevel.Information,
        Message = "Turn analyzed: tenant {TenantId}, intent {Intent}, {FieldCount} fields")]
    private static partial void TurnAnalyzed(ILogger logger, string tenantId, Intent intent, int fieldCount);

    // The exception's type and HTTP status only: messages from the client can quote the request.
    [LoggerMessage(EventId = 6002, EventName = "ModelCallFailed", Level = LogLevel.Error,
        Message = "Model call failed, turn treated as unclear: tenant {TenantId}, {ErrorType}, status {Status}")]
    private static partial void ModelCallFailed(ILogger logger, string tenantId, string errorType, int? status);

    [LoggerMessage(EventId = 6003, EventName = "ModelOutputUnusable", Level = LogLevel.Warning,
        Message = "Model output didn't match the schema, turn treated as unclear: tenant {TenantId}, finish reason {FinishReason}")]
    private static partial void ModelOutputUnusable(ILogger logger, string tenantId, string finishReason);
}

// One analyzer per tenant over the shared model pipeline. The tenant's layers go on top, so the
// tenant is fixed before anything else runs: TenantChatClient (span and usage), then the
// tenant's token budget, then the shared pipeline.
public sealed class ChatTurnAnalyzers(
    IChatClient model, ITenantTokenBudget budget, TenantBudgetLimits limits, ILoggerFactory loggers, TimeProvider? clock = null) : ITurnAnalyzerFactory
{
    public ITurnAnalyzer For(TenantContext tenant)
    {
        var budgeted = new TenantTokenBudgetClient(model, tenant, budget, limits, clock ?? TimeProvider.System, loggers.CreateLogger<TenantTokenBudgetClient>());
        return new ChatTurnAnalyzer(new TenantChatClient(budgeted, tenant), tenant, loggers.CreateLogger<ChatTurnAnalyzer>());
    }
}
