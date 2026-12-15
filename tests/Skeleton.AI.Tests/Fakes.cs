using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Azure.Core;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Skeleton.AI.Tests;

// A scripted model: returns the queued replies in order (JSON text, or an exception to throw)
// and records every call. Synthetic data only.
public sealed class FakeChatClient : IChatClient
{
    private readonly ConcurrentQueue<Func<ChatResponse>> _replies = new();

    public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

    public UsageDetails Usage { get; set; } = new() { InputTokenCount = 1200, OutputTokenCount = 80, TotalTokenCount = 1280 };

    public FakeChatClient Returns(string json)
    {
        _replies.Enqueue(() => new ChatResponse(new ChatMessage(ChatRole.Assistant, json))
        {
            Usage = Usage,
            ModelId = "gpt-4.1-mini",
            FinishReason = ChatFinishReason.Stop,
        });
        return this;
    }

    public FakeChatClient Throws(Exception exception)
    {
        _replies.Enqueue(() => throw exception);
        return this;
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(([.. messages], options));
        return Task.FromResult(_replies.TryDequeue(out var reply) ? reply() : throw new InvalidOperationException("No scripted reply left."));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-4.1-mini") : null;

    public void Dispose()
    {
    }
}

// Collects every span and measurement from every source while it's alive, so tests can check
// what telemetry carries.
public sealed class TelemetryCapture : IDisposable
{
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters = new();

    public TelemetryCapture()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Activities.Add,
        };
        ActivitySource.AddActivityListener(_activities);

        _meters.InstrumentPublished = (instrument, listener) => listener.EnableMeasurementEvents(instrument);
        _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meters.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meters.Start();
    }

    public ConcurrentBag<Activity> Activities { get; } = [];

    public ConcurrentBag<Measurement> Measurements { get; } = [];

    // Everything recorded, as text: names, tags, events and their tags.
    public string Everything()
    {
        var lines = new List<string>();
        foreach (var activity in Activities)
        {
            lines.Add($"{activity.Source.Name} {activity.DisplayName} {activity.StatusDescription}");
            lines.AddRange(activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"));
            foreach (var activityEvent in activity.Events)
            {
                lines.Add(activityEvent.Name);
                lines.AddRange(activityEvent.Tags.Select(tag => $"{tag.Key}={tag.Value}"));
            }
        }

        lines.AddRange(Measurements.SelectMany(measurement => measurement.Tags.Select(tag => $"{measurement.Name} {tag.Key}={tag.Value}")));
        return string.Join("\n", lines);
    }

    public IEnumerable<Measurement> Of(string name, string tenant) =>
        Measurements.Where(measurement => measurement.Name == name && Equals(measurement.Tag(ModelTelemetry.TenantTag), tenant));

    public void Dispose()
    {
        _activities.Dispose();
        _meters.Dispose();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
        Measurements.Add(new Measurement(instrument.Name, value, tags.ToArray()));

    public sealed record Measurement(string Name, double Value, KeyValuePair<string, object?>[] Tags)
    {
        public object? Tag(string key) => Tags.FirstOrDefault(tag => tag.Key == key).Value;
    }
}

public sealed record LogLine(LogLevel Level, EventId EventId, string Message);

public sealed class CollectingLoggerFactory : ILoggerFactory, ILoggerProvider
{
    public ConcurrentQueue<LogLine> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Collector(Lines);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Collector(ConcurrentQueue<LogLine> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(new LogLine(logLevel, eventId, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}

public sealed class FakeCredential : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new("fake-token", DateTimeOffset.UtcNow.AddHours(1));

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(GetToken(requestContext, cancellationToken));
}

// Tenant profiles for the token budget: each tenant's own budget, or none (the platform default).
// A tenant marked missing has no profile, as if its settings were gone.
public sealed class FakeProfiles : ITenantProfiles
{
    private static readonly ReplyCatalog Replies =
        ReplyCatalog.Create(Enum.GetValues<FixedReply>().ToDictionary(ReplyCatalog.SettingName, reply => $"Wording for {reply}"));

    private readonly Dictionary<TenantId, int?> _budgets = [];
    private readonly HashSet<TenantId> _missing = [];

    public FakeProfiles Budget(TenantContext tenant, int tokensPerMinute)
    {
        _budgets[tenant.TenantId] = tokensPerMinute;
        return this;
    }

    public FakeProfiles Missing(TenantContext tenant)
    {
        _missing.Add(tenant.TenantId);
        return this;
    }

    public Task<TenantProfile?> FindAsync(TenantContext tenant, CancellationToken cancellationToken) =>
        Task.FromResult(_missing.Contains(tenant.TenantId)
            ? null
            : new TenantProfile(
                new TenantRecord(tenant.TenantId, "Fictional Shop", new WebChatEntry("pk_test_fictionalshop0001", ["https://www.shop.example.com"])),
                Replies,
                _budgets.GetValueOrDefault(tenant.TenantId)));
}

public static class Budgets
{
    // The per-tenant pipeline with a budget no test that isn't about budgets will reach.
    public static ChatTurnAnalyzers Roomy(IChatClient model, ILoggerFactory loggers) =>
        new(model, new InMemoryTenantTokenBudget(TimeProvider.System), Limits(new FakeProfiles(), TokenBudgetLimits.MaxTokensPerMinute), loggers);

    public static TenantBudgetLimits Limits(FakeProfiles profiles, int defaultTokensPerMinute = ModelBudgetSettings.StandardTokensPerMinute) =>
        new(profiles, ModelBudgetSettings.Create(defaultTokensPerMinute));
}

// Synthetic turns. Phone numbers in the 555-01xx range, email on example.com.
public static class Turns
{
    public static AnalysisRequest Opening(string text) => new(text, [], BookingState.Start(), BookingForm.Default);

    public static AnalysisRequest With(BookingState state, string text, params TranscriptEntry[] history) => new(text, history, state, BookingForm.Default);
}
