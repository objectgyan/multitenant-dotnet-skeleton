using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Skeleton.Api.Chat;
using Skeleton.Core.Conversation;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Integration.Tests;

// The real API on the suite's Postgres, connected as the app role, with fixed signing keys, a
// clock the test controls, a scripted model and the security log captured.
public sealed class TestApi : IDisposable
{
    public const string CrossTenant = "CrossTenant";

    public static readonly byte[] CurrentKey = RandomNumberGenerator.GetBytes(32);
    public static readonly byte[] PreviousKey = RandomNumberGenerator.GetBytes(32);

    public static readonly Shop Northside = new("shop-northside", "pk_test_northside00000000001", "https://www.northside.example.com");
    public static readonly Shop Harbour = new("shop-harbour", "pk_test_harbour000000000001", "https://www.harbourbikes.example.com");

    private readonly WebApplicationFactory<Program> _factory;

    public TestApi(TenantDatabaseFixture db)
    {
        Db = db;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Skeleton", db.AppConnection);
            builder.UseSetting("ConnectionStrings:SkeletonMigrations", "");
            builder.UseSetting("Model:Endpoint", "");
            builder.UseSetting("Storage:ConnectionString", "");
            builder.UseSetting("SessionTokens:CurrentKeyId", "key-2");
            builder.UseSetting("SessionTokens:Keys:key-1", Convert.ToBase64String(PreviousKey));
            builder.UseSetting("SessionTokens:Keys:key-2", Convert.ToBase64String(CurrentKey));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<ITurnAnalyzer>(Analyzer);
                services.AddSingleton<ILoggerProvider>(Logs);
            });
        });
        Client = _factory.CreateClient();
    }

    public static SessionSigningKeys Keys => new("key-2", new Dictionary<string, byte[]> { ["key-1"] = PreviousKey, ["key-2"] = CurrentKey });

    public TenantDatabaseFixture Db { get; }

    public HttpClient Client { get; }

    public TestClock Clock { get; } = new(DateTimeOffset.UtcNow);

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
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/chat/sessions/{sessionId:D}/messages") { Content = JsonContent.Create(new { text }) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using var response = await Client.SendAsync(request, Ct);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<SendMessageResponse>(Ct) : null);
    }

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

public sealed record Shop(string TenantId, string Key, string Origin);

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
