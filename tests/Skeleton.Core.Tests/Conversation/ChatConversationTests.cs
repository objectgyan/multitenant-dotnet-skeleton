using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Tests.Conversation;

// The conversation service always works as the tenant it's given: that tenant's profile, that
// tenant's transcript and that tenant's analyzer.
public sealed class ChatConversationTests
{
    private static readonly TenantContext ShopA = new(TenantId.Parse("shop-a"));
    private static readonly TenantContext ShopB = new(TenantId.Parse("shop-b"));

    private readonly FakeStore _store = new();
    private readonly RecordingAnalyzers _analyzers = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ChatConversation Conversation() => new(new FakeProfiles(), _store, _analyzers);

    [Fact]
    public async Task A_session_opens_with_the_tenants_greeting_and_disclosure()
    {
        var session = Guid.NewGuid();

        await Conversation().StartAsync(ShopA, session, Ct);

        var view = await Conversation().ViewAsync(ShopA, session, Ct);
        view.Turns.ShouldBe([new TranscriptEntry(Speaker.Assistant, "Hi, welcome to Shop shop-a."), new TranscriptEntry(Speaker.Assistant, "I'm an AI assistant.")]);
    }

    [Fact]
    public async Task A_message_is_analyzed_by_its_own_tenants_analyzer_and_answered_in_its_wording()
    {
        var session = Guid.NewGuid();
        await Conversation().StartAsync(ShopA, session, Ct);
        _analyzers.Next = new TurnAnalysis(Intent.AsksPrice, 0.9, []);

        var outcome = await Conversation().SendAsync(ShopA, session, "how much for a tune-up?", Ct);

        outcome.Kind.ShouldBe(MessageOutcomeKind.Replied);
        outcome.Reply.ShouldBe("A mechanic gives prices after looking at the bike.");
        _analyzers.Tenants.ShouldBe([ShopA]);
        _analyzers.Requests.Single().History.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Another_tenants_session_doesnt_exist()
    {
        var session = Guid.NewGuid();
        await Conversation().StartAsync(ShopA, session, Ct);

        await Should.ThrowAsync<InvalidOperationException>(() => Conversation().ViewAsync(ShopB, session, Ct));
    }

    [Fact]
    public async Task A_turn_computed_from_a_stale_transcript_is_a_conflict()
    {
        var session = Guid.NewGuid();
        await Conversation().StartAsync(ShopA, session, Ct);
        _analyzers.Next = new TurnAnalysis(Intent.BookRepair, 0.9, []);
        _store.FailNextAppend = true;

        var outcome = await Conversation().SendAsync(ShopA, session, "I'd like to book a repair", Ct);

        outcome.Kind.ShouldBe(MessageOutcomeKind.Conflict);
        (await Conversation().ViewAsync(ShopA, session, Ct)).Turns.Count.ShouldBe(2);
    }

    private sealed class FakeProfiles : ITenantProfiles
    {
        public Task<TenantProfile?> FindAsync(TenantContext tenant, CancellationToken cancellationToken)
        {
            var id = tenant.TenantId.Value;
            var record = new TenantRecord(tenant.TenantId, $"Shop {id}", new WebChatEntry("pk_test_" + id.Replace("-", "", StringComparison.Ordinal) + "0000000000001", [$"https://www.{id}.example.com"]));
            return Task.FromResult<TenantProfile?>(new TenantProfile(record, TestReplies.Catalog($"Shop {id}")));
        }
    }

    private sealed class FakeStore : IConversationStore
    {
        private readonly Dictionary<(TenantId, Guid), ConversationSnapshot> _sessions = [];

        public bool FailNextAppend { get; set; }

        public Task<ConversationSnapshot?> LoadAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(_sessions.GetValueOrDefault((tenant.TenantId, sessionId)));

        public Task<bool> AppendAsync(TenantContext tenant, Guid sessionId, int expectedTurnCount, BookingState state, IReadOnlyList<TranscriptEntry> lines, CancellationToken cancellationToken)
        {
            var key = (tenant.TenantId, sessionId);
            var turns = _sessions.GetValueOrDefault(key)?.Turns ?? [];
            if (FailNextAppend || turns.Count != expectedTurnCount)
            {
                FailNextAppend = false;
                return Task.FromResult(false);
            }

            _sessions[key] = new ConversationSnapshot(state, [.. turns, .. lines]);
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingAnalyzers : ITurnAnalyzerFactory, ITurnAnalyzer
    {
        public TurnAnalysis Next { get; set; } = new(Intent.Unknown, 0, []);

        public List<TenantContext> Tenants { get; } = [];

        public List<AnalysisRequest> Requests { get; } = [];

        public ITurnAnalyzer For(TenantContext tenant)
        {
            Tenants.Add(tenant);
            return this;
        }

        public Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Next);
        }
    }
}
