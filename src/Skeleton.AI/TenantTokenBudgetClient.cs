using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Skeleton.Core.Tenancy;

namespace Skeleton.AI;

// Enforces the tenant's tokens-per-minute budget, directly under TenantChatClient and above the
// shared pipeline, so one shop can't use up the shared deployment and get every other shop
// throttled (README checkpoint 11). It closes over the TenantContext like TenantChatClient does.
//
// Each call reserves its worst case before the model is called: the prompt estimate plus the
// output cap. Afterwards the reservation becomes the actual usage and the difference is
// refunded. A call that fails or is cancelled releases its reservation; one with no usage
// reported keeps it, which errs on the safe side. Over budget, the model isn't called and
// TenantBudgetExceededException goes up to the endpoint, which answers 429. Logs and metrics
// carry the tenant, the budget and the window, never the prompt or token counts.
public sealed partial class TenantTokenBudgetClient : DelegatingChatClient
{
    private readonly TenantContext _tenant;
    private readonly ITenantTokenBudget _budget;
    private readonly TenantBudgetLimits _limits;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public TenantTokenBudgetClient(
        IChatClient inner, TenantContext tenant, ITenantTokenBudget budget, TenantBudgetLimits limits, TimeProvider clock, ILogger<TenantTokenBudgetClient> logger)
        : base(inner)
    {
        _tenant = tenant ?? throw new ArgumentNullException(nameof(tenant));
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        IList<ChatMessage> prompt = messages as IList<ChatMessage> ?? [.. messages];
        var reservation = await ReserveAsync(prompt, options, cancellationToken).ConfigureAwait(false);

        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(prompt, options, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseAsync(reservation).ConfigureAwait(false);
            throw;
        }

        await SettleAsync(reservation, response.Usage).ConfigureAwait(false);
        return response;
    }

    // A stream that completes is settled to its reported usage, and one that fails or is
    // cancelled is released. One the caller abandons part way keeps its reservation: the
    // model spent tokens on it, and nothing reports how many.
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IList<ChatMessage> prompt = messages as IList<ChatMessage> ?? [.. messages];
        var reservation = await ReserveAsync(prompt, options, cancellationToken).ConfigureAwait(false);

        UsageDetails? usage = null;
        var completed = false;
        var failed = false;
        try
        {
            await using var updates = base.GetStreamingResponseAsync(prompt, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch
                {
                    failed = true;
                    throw;
                }

                foreach (var content in updates.Current.Contents.OfType<UsageContent>())
                {
                    usage ??= new UsageDetails();
                    usage.Add(content.Details);
                }

                yield return updates.Current;
            }

            completed = true;
        }
        finally
        {
            if (completed)
            {
                await SettleAsync(reservation, usage).ConfigureAwait(false);
            }
            else if (failed)
            {
                await ReleaseAsync(reservation).ConfigureAwait(false);
            }
        }
    }

    private async Task<TokenReservation> ReserveAsync(IList<ChatMessage> prompt, ChatOptions? options, CancellationToken cancellationToken)
    {
        var tokens = TokenEstimate.For(prompt, options) + (options?.MaxOutputTokens ?? ChatTurnAnalyzer.MaxOutputTokens);
        var limit = 0;
        try
        {
            limit = await _limits.ForAsync(_tenant, cancellationToken).ConfigureAwait(false);
            return await _budget.ReserveAsync(_tenant, tokens, limit, cancellationToken).ConfigureAwait(false);
        }
        catch (TenantBudgetExceededException)
        {
            ModelBudgetExceeded(_logger, _tenant.TenantId.Value, limit, SlidingTokenWindow.StartOf(_clock.GetUtcNow()));
            Count("budget");
            throw;
        }
        catch (TenantBudgetUnavailableException)
        {
            ModelBudgetUnavailable(_logger, _tenant.TenantId.Value);
            Count("unavailable");
            throw;
        }
    }

    // Usage the service didn't report keeps the whole reservation.
    private Task SettleAsync(TokenReservation reservation, UsageDetails? usage)
    {
        var actual = usage?.TotalTokenCount ?? (usage?.InputTokenCount + usage?.OutputTokenCount);
        return actual is { } tokens ? AdjustAsync(reservation, tokens) : Task.CompletedTask;
    }

    private Task ReleaseAsync(TokenReservation reservation) => AdjustAsync(reservation, 0);

    // A settle that fails leaves the reservation in place: the budget can only be overcounted,
    // never undercounted, and the call itself already succeeded or failed on its own.
    private async Task AdjustAsync(TokenReservation reservation, long actualTokens)
    {
        try
        {
            await _budget.SettleAsync(_tenant, reservation, actualTokens).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ModelBudgetNotSettled(_logger, _tenant.TenantId.Value, exception.GetType().Name);
        }
    }

    private void Count(string reason) =>
        ModelTelemetry.Rejections.Add(1, new(ModelTelemetry.TenantTag, _tenant.TenantId.Value), new(ModelTelemetry.ReasonTag, reason));

    [LoggerMessage(EventId = 6004, EventName = "ModelBudgetExceeded", Level = LogLevel.Warning,
        Message = "Model call refused, token budget used up: tenant {TenantId}, budget {TokensPerMinute} tokens a minute, window {WindowStart}")]
    private static partial void ModelBudgetExceeded(ILogger logger, string tenantId, int tokensPerMinute, DateTimeOffset windowStart);

    [LoggerMessage(EventId = 6005, EventName = "ModelBudgetUnavailable", Level = LogLevel.Error,
        Message = "Model call refused, token budget couldn't be checked: tenant {TenantId}")]
    private static partial void ModelBudgetUnavailable(ILogger logger, string tenantId);

    [LoggerMessage(EventId = 6006, EventName = "ModelBudgetNotSettled", Level = LogLevel.Warning,
        Message = "Token reservation kept, it couldn't be settled: tenant {TenantId}, {ErrorType}")]
    private static partial void ModelBudgetNotSettled(ILogger logger, string tenantId, string errorType);
}

// A deliberately high estimate of a prompt's input tokens, for the reservation: about 3
// characters a token (English text averages nearer 4), plus a little per message and per call
// for the chat format, plus the response schema the model is held to.
public static class TokenEstimate
{
    public const int CharactersPerToken = 3;
    public const int PerMessage = 10;
    public const int PerCall = 50;

    public static int For(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);

        long characters = 0;
        var count = 0;
        foreach (var message in messages)
        {
            characters += message.Text.Length;
            count++;
        }

        characters += options?.Instructions?.Length ?? 0;
        if (options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema })
        {
            characters += schema.GetRawText().Length;
        }

        var tokens = ((characters + CharactersPerToken - 1) / CharactersPerToken) + ((long)PerMessage * count) + PerCall;
        return (int)Math.Min(tokens, int.MaxValue);
    }
}
