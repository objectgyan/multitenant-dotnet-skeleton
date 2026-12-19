using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Skeleton.Api;
using Skeleton.Api.Chat;
using Skeleton.Core.Conversation;
using Skeleton.Core.Webhooks;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Integration.Tests;

// How a TestApi runs the model. By default a scripted analyzer stands in for the whole model
// call. With Model set, the real per-tenant pipeline runs (TenantChatClient, the tenant's token
// budget in Postgres) over that scripted chat client, so capacity can be tested end to end.
public sealed record TestApiOptions
{
    public ScriptedChatClient? Model { get; init; }

    // ModelBudget:DefaultTokensPerMinute for this instance.
    public int? DefaultTokensPerMinute { get; init; }

    // Where the clock starts. Token budgets are counted per minute of this clock, so tests that
    // spend them start at their own minute and can't see each other's windows.
    public DateTimeOffset? Start { get; init; }

    // Blob storage (Azurite) for the export downloads; none by default.
    public string? StorageConnection { get; init; }

    // Webhook signing keys beyond the two shops', by tenant ID.
    public IReadOnlyDictionary<string, string> WebhookKeys { get; init; } = new Dictionary<string, string>();
}

// The real API on the suite's Postgres, connected as the app role, with fixed signing keys, a
// clock the test controls, a scripted model and the security log captured.
public sealed class TestApi : IDisposable
{
    public const string CrossTenant = "CrossTenant";

    public static readonly byte[] CurrentKey = RandomNumberGenerator.GetBytes(32);
    public static readonly byte[] PreviousKey = RandomNumberGenerator.GetBytes(32);
    public static readonly byte[] ExportLinkKey = RandomNumberGenerator.GetBytes(32);

    // Each shop's own webhook signing key (its tenant secret "webhook-signing-key").
    public static readonly string NorthsideWebhookKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public static readonly string HarbourWebhookKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public static readonly Shop Northside = new("shop-northside", "pk_test_northside00000000001", "https://www.northside.example.com", "wh_test_northside0000000001");
    public static readonly Shop Harbour = new("shop-harbour", "pk_test_harbour000000000001", "https://www.harbourbikes.example.com", "wh_test_harbour00000000001");

    private readonly WebApplicationFactory<Program> _factory;

    public TestApi(TenantDatabaseFixture db, TestApiOptions? options = null)
    {
        Db = db;
        Clock = new TestClock(options?.Start ?? DateTimeOffset.UtcNow);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Skeleton", db.AppConnection);
            builder.UseSetting("ConnectionStrings:SkeletonMigrations", "");
            builder.UseSetting("Model:Endpoint", "");
            builder.UseSetting("Storage:ConnectionString", options?.StorageConnection ?? "");
            builder.UseSetting("KeyVault:Uri", "");
            builder.UseSetting("ExportLinks:CurrentKeyId", "links-1");
            builder.UseSetting("ExportLinks:Keys:links-1", Convert.ToBase64String(ExportLinkKey));
            builder.UseSetting($"TenantSecrets:{Northside.TenantId}:webhook-signing-key", NorthsideWebhookKey);
            builder.UseSetting($"TenantSecrets:{Harbour.TenantId}:webhook-signing-key", HarbourWebhookKey);
            foreach (var (tenant, key) in options?.WebhookKeys ?? new Dictionary<string, string>())
            {
                builder.UseSetting($"TenantSecrets:{tenant}:webhook-signing-key", key);
            }

            builder.UseSetting("SessionTokens:CurrentKeyId", "key-2");
            builder.UseSetting("SessionTokens:Keys:key-1", Convert.ToBase64String(PreviousKey));
            builder.UseSetting("SessionTokens:Keys:key-2", Convert.ToBase64String(CurrentKey));
            if (options?.DefaultTokensPerMinute is { } tokens)
            {
                builder.UseSetting("ModelBudget:DefaultTokensPerMinute", tokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<ITurnAnalyzer>(Analyzer);
                services.AddSingleton<ILoggerProvider>(Logs);
                if (options?.Model is { } model)
                {
                    services.AddSingleton<IChatClient>(model);
                    services.AddSingleton<ITurnAnalyzerFactory>(SkeletonServices.BudgetedAnalyzers);
                }
            });
        });
        Client = _factory.CreateClient();
    }

    public static SessionSigningKeys Keys => new("key-2", new Dictionary<string, byte[]> { ["key-1"] = PreviousKey, ["key-2"] = CurrentKey });

    public static ExportLinkKeys LinkKeys => new("links-1", new Dictionary<string, byte[]> { ["links-1"] = ExportLinkKey });

    public TenantDatabaseFixture Db { get; }

    public HttpClient Client { get; }

    public TestClock Clock { get; }

    public ScriptedAnalyzer Analyzer { get; } = new();

    public LogCollector Logs { get; } = new();

    public IServiceProvider Services => _factory.Services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
    }

    public async Task<HttpResponseMessage> StartResponseAsync(string? key, string? origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/sessions") { Content = JsonContent.Create(new { publicKey = key }) };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await Client.SendAsync(request, Ct);
    }

    public async Task<StartSessionResponse> StartAsync(Shop shop)
    {
        using var response = await StartResponseAsync(shop.Key, shop.Origin);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<StartSessionResponse>(Ct))!;
    }

    public async Task<(HttpStatusCode Status, SendMessageResponse? Body)> SendAsync(Guid sessionId, string? token, string text, string? origin = null)
    {
        using var response = await SendResponseAsync(sessionId, token, text, origin);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SendMessageResponse>(Ct) : null);
    }

    public async Task<HttpResponseMessage> SendResponseAsync(Guid sessionId, string? token, string text, string? origin = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/chat/sessions/{sessionId:D}/messages") { Content = JsonContent.Create(new { text }) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await Client.SendAsync(request, Ct);
    }

    // A booking request made all the way through: every field in one turn, so the session ends
    // Requested. Synthetic values only.
    public async Task<StartSessionResponse> BookAsync(Shop shop, string name = "Robin Example", string issue = "The chain keeps slipping")
    {
        var session = await StartAsync(shop);
        Analyzer.Answer(new TurnAnalysis(Intent.BookRepair, 0.95,
        [
            new ExtractedField(BookingForm.BikeType, "road", 0.95),
            new ExtractedField(BookingForm.Issue, issue, 0.95),
            new ExtractedField(BookingForm.PreferredDay, "tuesday", 0.95),
            new ExtractedField(BookingForm.Name, name, 0.95),
            new ExtractedField(BookingForm.Email, "robin@example.com", 0.95),
        ]));

        var (status, body) = await SendAsync(session.SessionId, session.Token, $"Book my road bike in, {issue}");
        status.ShouldBe(HttpStatusCode.OK);
        body!.State.ShouldBe("requested");
        return session;
    }

    // A webhook call to a shop's endpoint, signed with the given key at the API clock's time.
    public async Task<HttpResponseMessage> PostWebhookAsync(string endpointId, string body, string? key, DateTimeOffset? signedAt = null)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/webhooks/workshop/{endpointId}") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (key is not null)
        {
            request.Headers.Add(WebhookSignature.Header, WebhookSignature.Create(key, signedAt ?? Clock.Now, bytes));
        }

        return await Client.SendAsync(request, Ct);
    }

    // A problem's JSON without its traceId, which is different on every response, so two refusals
    // can be compared.
    public static string WithoutTraceId(string problem)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(problem)!.AsObject();
        json.Remove("traceId");
        return json.ToJsonString();
    }

    public static string BookingConfirmed(string eventId, Guid bookingId, string day = "wednesday", string extra = "") =>
        $$"""{ "id": "{{eventId}}", "type": "booking.confirmed", "bookingId": "{{bookingId}}", "dropOffDay": "{{day}}"{{extra}} }""";

    public async Task<HttpResponseMessage> GetAsync(Guid sessionId, string? token, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/chat/sessions/{sessionId:D}");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await Client.SendAsync(request, Ct);
    }
}

public sealed record Shop(string TenantId, string Key, string Origin, string WebhookEndpoint);

// The model, scripted per test: answers come from the queue, then Unknown. Records what it was
// sent, so tests can check what the model saw.
public sealed class ScriptedAnalyzer : ITurnAnalyzer
{
    private readonly ConcurrentQueue<TurnAnalysis> _answers = new();
    private readonly ConcurrentQueue<AnalysisRequest> _requests = new();

    public IReadOnlyList<AnalysisRequest> Requests => [.. _requests];

    public void Answer(params TurnAnalysis[] answers)
    {
        foreach (var answer in answers)
        {
            _answers.Enqueue(answer);
        }
    }

    public Task<TurnAnalysis> AnalyzeAsync(AnalysisRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return Task.FromResult(_answers.TryDequeue(out var answer) ? answer : new TurnAnalysis(Intent.Unknown, 0, []));
    }
}

// The model's side of the real per-tenant pipeline: every call answers with the same small
// analysis and reports the given usage, and calls are counted. Synthetic data only.
public sealed class ScriptedChatClient(int tokensPerCall) : IChatClient
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{ "intent": "BookRepair", "confidence": 0.9, "fields": [] }"""))
        {
            Usage = new UsageDetails { InputTokenCount = tokensPerCall - 100, OutputTokenCount = 100, TotalTokenCount = tokensPerCall },
            FinishReason = ChatFinishReason.Stop,
        });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The turn analyzer doesn't stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

public sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

public sealed record LoggedEvent(string Category, EventId EventId, string Message);

public sealed class LogCollector : ILoggerProvider
{
    private readonly ConcurrentQueue<LoggedEvent> _events = new();

    public IReadOnlyList<LoggedEvent> Events => [.. _events];

    public IReadOnlyList<LoggedEvent> Security => [.. _events.Where(entry => entry.Category == "Skeleton.Security")];

    public ILogger CreateLogger(string categoryName) => new Collector(categoryName, _events);

    public void Dispose()
    {
    }

    private sealed class Collector(string category, ConcurrentQueue<LoggedEvent> events) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            events.Enqueue(new LoggedEvent(category, eventId, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}
