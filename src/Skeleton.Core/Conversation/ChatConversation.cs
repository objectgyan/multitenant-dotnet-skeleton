using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Conversation;

public sealed record PipelineTurn(TurnAnalysis Analysis, BookingTurn Turn);

// One turn, in a fixed order: check the message, one model call, then the state machine. The
// model sees only this session's recent lines and state.
public sealed class ConversationPipeline(ITurnAnalyzer analyzer, BookingForm form)
{
    public const int MaxMessageLength = 2_000;

    // The lines of history the model sees.
    public const int HistoryLines = 12;

    public async Task<PipelineTurn> RunAsync(BookingState state, string message, IReadOnlyList<TranscriptEntry> history, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(message) || message.Length > MaxMessageLength)
        {
            throw new ArgumentException($"A message is 1 to {MaxMessageLength} characters.", nameof(message));
        }

        var request = new AnalysisRequest(message.Trim(), [.. history.TakeLast(HistoryLines)], state, form);
        var analysis = await analyzer.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
        return new PipelineTurn(analysis, BookingStateMachine.Next(state, analysis, form));
    }
}

public enum MessageOutcomeKind
{
    Replied,
    Conflict,
}

public sealed record MessageOutcome(MessageOutcomeKind Kind, string? Reply, BookingPhase Phase);

public sealed record ConversationView(TenantProfile Profile, BookingState State, IReadOnlyList<TranscriptEntry> Turns);

// The web chat conversation for one tenant's session. Every call takes the TenantContext the
// entry or session check set; the profile, the transcript and the model analyzer are all that
// tenant's.
public sealed class ChatConversation(ITenantProfiles profiles, IConversationStore store, ITurnAnalyzerFactory analyzers)
{
    public async Task<TenantProfile> ProfileAsync(TenantContext tenant, CancellationToken cancellationToken) =>
        await profiles.FindAsync(tenant, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The tenant has no valid settings.");

    // The greeting and the AI disclosure open every transcript.
    public async Task StartAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken)
    {
        var profile = await ProfileAsync(tenant, cancellationToken).ConfigureAwait(false);
        TranscriptEntry[] opening =
        [
            new(Speaker.Assistant, profile.Replies[FixedReply.Greeting]),
            new(Speaker.Assistant, profile.Replies[FixedReply.Disclosure]),
        ];

        if (!await store.AppendAsync(tenant, sessionId, 0, BookingState.Start(), opening, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The session already has a transcript.");
        }
    }

    public async Task<ConversationView> ViewAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken)
    {
        var profile = await ProfileAsync(tenant, cancellationToken).ConfigureAwait(false);
        var snapshot = await store.LoadAsync(tenant, sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The session has no transcript.");
        return new ConversationView(profile, snapshot.State, snapshot.Turns);
    }

    public async Task<MessageOutcome> SendAsync(TenantContext tenant, Guid sessionId, string text, CancellationToken cancellationToken)
    {
        var view = await ViewAsync(tenant, sessionId, cancellationToken).ConfigureAwait(false);
        var pipeline = new ConversationPipeline(analyzers.For(tenant), BookingForm.Default);
        var result = await pipeline.RunAsync(view.State, text, view.Turns, cancellationToken).ConfigureAwait(false);

        var reply = string.Join("\n\n", BookingStateMachine.Say(view.Profile.Replies, result.Turn.Actions));
        TranscriptEntry[] lines = [new(Speaker.Customer, text.Trim()), new(Speaker.Assistant, reply)];

        var saved = await store.AppendAsync(tenant, sessionId, view.Turns.Count, result.Turn.State, lines, cancellationToken).ConfigureAwait(false);
        return saved
            ? new MessageOutcome(MessageOutcomeKind.Replied, reply, result.Turn.State.Phase)
            : new MessageOutcome(MessageOutcomeKind.Conflict, null, view.State.Phase);
    }
}
