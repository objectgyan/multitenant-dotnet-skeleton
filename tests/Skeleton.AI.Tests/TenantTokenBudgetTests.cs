using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.AI.Tests;

// The tenant token budget in the model pipeline (README checkpoint 11): a call reserves its
// worst case, settles to what it used, gives everything back when it fails, and never reaches
// the model when the tenant is over budget. Serial, because it reads process-wide telemetry.
[Collection(nameof(TelemetryCollection))]
public sealed class TenantTokenBudgetTests
{
    private const string Marker = "Jordan Sample 613-555-0147";

    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));
    private static readonly TenantContext Harbour = new(TenantId.Parse("shop-harbour"));

    private static readonly ChatMessage[] Prompt = [new(ChatRole.System, "You classify bike repair requests."), new(ChatRole.User, "Book a repair for my road bike")];

    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 15, 14, 0, 10, TimeSpan.Zero));
    private readonly FakeChatClient _model = new();
    private readonly FakeProfiles _profiles = new();
    private readonly CollectingLoggerFactory _logs = new();
    private readonly InMemoryTenantTokenBudget _budget;

    public TenantTokenBudgetTests() => _budget = new InMemoryTenantTokenBudget(_clock);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // What one call reserves before the model runs.
    private static int Reservation => TokenEstimate.For(Prompt, Options()) + ChatTurnAnalyzer.MaxOutputTokens;

    [Fact]
    public async Task A_call_reserves_its_worst_case_then_settles_to_what_it_used()
    {
        long reservedDuringCall = 0;
        var peeking = new PeekingChatClient(_model, () => reservedDuringCall = _budget.Used(Northside, _clock.GetUtcNow()));
        _model.Returns(Json);

        await Client(peeking).GetResponseAsync(Prompt, Options(), Ct);

        reservedDuringCall.ShouldBe(Reservation);
        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(1280);
    }

    [Fact]
    public async Task A_budget_exactly_met_is_allowed()
    {
        _profiles.Budget(Northside, 10_000);
        await _budget.ReserveAsync(Northside, 10_000 - Reservation, 10_000, Ct);
        _model.Returns(Json);

        await Client(_model).GetResponseAsync(Prompt, Options(), Ct);

        _model.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task One_token_over_is_refused_without_calling_the_model()
    {
        _profiles.Budget(Northside, 10_000);
        await _budget.ReserveAsync(Northside, 10_000 - Reservation + 1, 10_000, Ct);

        var refused = await Should.ThrowAsync<TenantBudgetExceededException>(() => Client(_model).GetResponseAsync(Prompt, Options(), Ct));

        _model.Calls.ShouldBeEmpty();
        refused.RetryAfter.ShouldBe(TimeSpan.FromSeconds(50));
        refused.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task A_failed_call_gives_its_reservation_back()
    {
        _model.Throws(new InvalidOperationException("upstream failed"));

        await Should.ThrowAsync<InvalidOperationException>(() => Client(_model).GetResponseAsync(Prompt, Options(), Ct));

        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(0);
    }

    [Fact]
    public async Task A_cancelled_call_gives_its_reservation_back()
    {
        _model.Throws(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(() => Client(_model).GetResponseAsync(Prompt, Options(), Ct));

        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(0);
    }

    [Fact]
    public async Task A_response_without_usage_keeps_its_whole_reservation()
    {
        _model.Usage = null!;
        _model.Returns(Json);

        await Client(_model).GetResponseAsync(Prompt, Options(), Ct);

        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(Reservation);
    }

    [Fact]
    public async Task A_completed_stream_settles_to_its_reported_usage()
    {
        _model.Returns(Json);

        await foreach (var _ in Client(_model).GetStreamingResponseAsync(Prompt, Options(), Ct))
        {
        }

        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(1280);
    }

    [Fact]
    public async Task A_failed_stream_gives_its_reservation_back()
    {
        _model.Throws(new InvalidOperationException("upstream failed"));

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in Client(_model).GetStreamingResponseAsync(Prompt, Options(), Ct))
            {
            }
        });

        _budget.Used(Northside, _clock.GetUtcNow()).ShouldBe(0);
    }

    [Fact]
    public async Task A_refused_stream_never_reaches_the_model()
    {
        _profiles.Budget(Northside, 10_000);
        await _budget.ReserveAsync(Northside, 10_000, 10_000, Ct);

        await Should.ThrowAsync<TenantBudgetExceededException>(async () =>
        {
            await foreach (var _ in Client(_model).GetStreamingResponseAsync(Prompt, Options(), Ct))
            {
            }
        });

        _model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task One_tenant_over_budget_leaves_the_other_untouched()
    {
        _profiles.Budget(Northside, 10_000).Budget(Harbour, 10_000);
        await _budget.ReserveAsync(Northside, 10_000, 10_000, Ct);
        _model.Returns(Json);

        await Should.ThrowAsync<TenantBudgetExceededException>(() => Client(_model, Northside).GetResponseAsync(Prompt, Options(), Ct));
        await Client(_model, Harbour).GetResponseAsync(Prompt, Options(), Ct);

        _model.Calls.Count.ShouldBe(1);
        _budget.Used(Harbour, _clock.GetUtcNow()).ShouldBe(1280);
    }

    [Fact]
    public async Task A_tenant_without_settings_gets_no_model_calls()
    {
        _profiles.Missing(Northside);

        await Should.ThrowAsync<TenantBudgetUnavailableException>(() => Client(_model).GetResponseAsync(Prompt, Options(), Ct));

        _model.Calls.ShouldBeEmpty();
        _logs.Lines.ShouldContain(line => line.EventId.Id == 6005);
    }

    [Fact]
    public async Task Without_its_own_budget_a_tenant_gets_the_platform_default()
    {
        var limits = Budgets.Limits(_profiles, 5_000);
        await _budget.ReserveAsync(Northside, 5_000 - Reservation + 1, int.MaxValue, Ct);
        var client = new TenantTokenBudgetClient(_model, Northside, _budget, limits, _clock, new Logger<TenantTokenBudgetClient>(_logs));

        await Should.ThrowAsync<TenantBudgetExceededException>(() => client.GetResponseAsync(Prompt, Options(), Ct));
    }

    // Through the whole per-tenant pipeline: the refusal isn't swallowed as an unclear turn, it's
    // logged and counted without content, and the tenant's span says "rejected", not "failed".
    [Fact]
    public async Task A_refusal_goes_up_as_a_refusal_and_is_logged_and_counted_without_content()
    {
        using var capture = new TelemetryCapture();
        _profiles.Budget(Northside, 5_000);
        await _budget.ReserveAsync(Northside, 5_000, 5_000, Ct);
        var analyzers = new ChatTurnAnalyzers(ModelClients.WithTelemetry(_model), _budget, Budgets.Limits(_profiles), _logs, _clock);

        await Should.ThrowAsync<TenantBudgetExceededException>(() => analyzers.For(Northside).AnalyzeAsync(Turns.Opening(Marker), Ct));

        _model.Calls.ShouldBeEmpty();
        var refusal = _logs.Lines.Single(line => line.EventId.Id == 6004);
        refusal.Level.ShouldBe(LogLevel.Warning);
        refusal.Message.ShouldContain("shop-northside");
        refusal.Message.ShouldContain("5000");
        _logs.Lines.ShouldNotContain(line => line.EventId.Id == 6002);
        string.Join("\n", _logs.Lines.Select(line => line.Message)).ShouldNotContain("Jordan");

        capture.Of(ModelTelemetry.RejectionsMetric, "shop-northside").Single().Tag(ModelTelemetry.ReasonTag).ShouldBe("budget");
        capture.Of(ModelTelemetry.CallsMetric, "shop-northside").Single().Tag(ModelTelemetry.OutcomeTag).ShouldBe("rejected");
        capture.Everything().ShouldNotContain("Jordan");
    }

    // The sliding minute

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(30, 0.5)]
    [InlineData(45, 0.25)]
    public void The_previous_window_counts_for_the_share_of_it_the_last_minute_still_covers(int second, double carry) =>
        SlidingTokenWindow.CarryFactor(new DateTimeOffset(2026, 12, 15, 14, 0, second, TimeSpan.Zero)).ShouldBe(carry);

    [Fact]
    public async Task Tokens_spent_at_the_end_of_one_minute_still_count_early_in_the_next()
    {
        _clock.Set(new DateTimeOffset(2026, 12, 15, 14, 0, 55, TimeSpan.Zero));
        await _budget.ReserveAsync(Northside, 8_000, 10_000, Ct);

        // A plain fixed window would allow another 10,000 here; the sliding minute still holds 7,200.
        _clock.Set(new DateTimeOffset(2026, 12, 15, 14, 1, 6, TimeSpan.Zero));
        await Should.ThrowAsync<TenantBudgetExceededException>(() => _budget.ReserveAsync(Northside, 3_000, 10_000, Ct));
        await _budget.ReserveAsync(Northside, 2_800, 10_000, Ct);

        _clock.Set(new DateTimeOffset(2026, 12, 15, 14, 2, 59, TimeSpan.Zero));
        await _budget.ReserveAsync(Northside, 7_000, 10_000, Ct);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(10, 50)]
    [InlineData(59, 1)]
    public void Retry_after_is_the_rest_of_the_current_window(int second, int seconds) =>
        SlidingTokenWindow.RetryAfter(new DateTimeOffset(2026, 12, 15, 14, 0, second, 500, TimeSpan.Zero))
            .ShouldBe(TimeSpan.FromSeconds(second == 0 ? 60 : seconds));

    [Fact]
    public async Task A_reservation_bigger_than_the_whole_budget_is_refused() =>
        await Should.ThrowAsync<TenantBudgetExceededException>(() => _budget.ReserveAsync(Northside, 10_001, 10_000, Ct));

    [Theory]
    [InlineData(4_999, false)]
    [InlineData(5_000, true)]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    public void Budgets_must_fit_a_turn_and_stay_sane(int tokensPerMinute, bool valid)
    {
        TokenBudgetLimits.IsValid(tokensPerMinute).ShouldBe(valid);
        if (valid)
        {
            ModelBudgetSettings.Create(tokensPerMinute).DefaultTokensPerMinute.ShouldBe(tokensPerMinute);
        }
        else
        {
            Should.Throw<InvalidOperationException>(() => ModelBudgetSettings.Create(tokensPerMinute)).Message.ShouldNotContain(tokensPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void The_estimate_errs_high_and_counts_the_response_schema()
    {
        var plain = TokenEstimate.For(Prompt, new ChatOptions());
        var characters = Prompt.Sum(message => message.Text.Length);
        plain.ShouldBe(((characters + 2) / 3) + (2 * TokenEstimate.PerMessage) + TokenEstimate.PerCall);
        plain.ShouldBeGreaterThan(characters / 4);

        TokenEstimate.For(Prompt, Options()).ShouldBeGreaterThan(plain);
    }

    // With a JSON schema, as ChatTurnAnalyzer sends.
    private static ChatOptions Options()
    {
        var options = ChatTurnAnalyzer.Options();
        options.ResponseFormat = ChatResponseFormat.ForJsonSchema(System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"intent":{"type":"string"}}}""").RootElement);
        return options;
    }

    private TenantTokenBudgetClient Client(IChatClient inner, TenantContext? tenant = null) =>
        new(inner, tenant ?? Northside, _budget, Budgets.Limits(_profiles), _clock, new Logger<TenantTokenBudgetClient>(_logs));

    private static string Json => """{ "intent": "BookRepair", "confidence": 0.9, "fields": [] }""";

    // Runs a check while the model "is" being called.
    private sealed class PeekingChatClient(IChatClient inner, Action duringCall) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            duringCall();
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}

public sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Set(DateTimeOffset now) => _now = now;
}
