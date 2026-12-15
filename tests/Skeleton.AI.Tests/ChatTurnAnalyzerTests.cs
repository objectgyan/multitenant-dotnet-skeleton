using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.AI.Tests;

public sealed class ChatTurnAnalyzerTests
{
    private const string Marker = "Jordan Sample 613-555-0147";

    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));

    private readonly FakeChatClient _model = new();
    private readonly CollectingLoggerFactory _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_call_returns_a_typed_analysis()
    {
        _model.Returns("""
            {
              "intent": "BookRepair",
              "confidence": 0.93,
              "fields": [
                { "path": "bike.type", "value": " road ", "confidence": 0.98 },
                { "path": "repair.issue", "value": "rear brake squeals", "confidence": 0.9 }
              ]
            }
            """);

        var analysis = await Analyzer().AnalyzeAsync(Turns.Opening("My road bike's rear brake squeals"), Ct);

        _model.Calls.Count.ShouldBe(1);
        analysis.Intent.ShouldBe(Intent.BookRepair);
        analysis.Confidence.ShouldBe(0.93);
        analysis.Fields.ShouldBe([new ExtractedField("bike.type", "road", 0.98), new ExtractedField("repair.issue", "rear brake squeals", 0.9)]);
        _logs.Lines.ShouldContain(line => line.EventId.Id == 6001);
    }

    [Fact]
    public async Task The_call_is_at_temperature_0_with_the_output_held_to_a_json_schema()
    {
        _model.Returns(Json(Intent.OffTopic));

        await Analyzer().AnalyzeAsync(Turns.Opening("Tell me a joke"), Ct);

        var options = _model.Calls.Single().Options.ShouldNotBeNull();
        options.Temperature.ShouldBe(0f);
        options.MaxOutputTokens.ShouldBe(ChatTurnAnalyzer.MaxOutputTokens);
        var schema = options.ResponseFormat.ShouldBeOfType<ChatResponseFormatJson>().Schema.ShouldNotBeNull().GetRawText();
        foreach (var property in new[] { "intent", "confidence", "fields" })
        {
            schema.ShouldContain($"\"{property}\"");
        }
    }

    [Fact]
    public async Task A_failed_call_is_an_unclear_turn_logged_without_content()
    {
        _model.Throws(new ClientResultException($"upstream echoed: {Marker}", new FakeResponse(429)));

        var analysis = await Analyzer().AnalyzeAsync(Turns.Opening(Marker), Ct);

        analysis.ShouldBe(TurnAnalysisOutput.Unusable);
        var line = _logs.Lines.Single(entry => entry.EventId.Id == 6002);
        line.Level.ShouldBe(LogLevel.Error);
        line.Message.ShouldContain("status 429");
        line.Message.ShouldContain("shop-northside");
        _logs.Lines.ShouldAllBe(entry => !entry.Message.Contains("Jordan") && !entry.Message.Contains("555-0147"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "intent": "Teleport", "confidence": 1 }""")]
    [InlineData("[]")]
    public async Task Output_that_doesnt_match_the_schema_is_an_unclear_turn(string reply)
    {
        _model.Returns(reply);

        (await Analyzer().AnalyzeAsync(Turns.Opening("Book a repair"), Ct)).ShouldBe(TurnAnalysisOutput.Unusable);
        _logs.Lines.ShouldContain(line => line.EventId.Id == 6003);
    }

    [Fact]
    public async Task Values_are_bounded_before_the_state_machine_sees_them()
    {
        var tooLong = new string('x', TurnAnalysisOutput.MaxValueLength + 1);
        _model.Returns($$"""
            {
              "intent": "BookRepair",
              "confidence": 7,
              "fields": [
                { "path": "repair.issue", "value": "{{tooLong}}", "confidence": 0.9 },
                { "path": "", "value": "x", "confidence": 0.9 },
                { "path": "customer.name", "value": "Robin Example", "confidence": -3 }
              ]
            }
            """);

        var analysis = await Analyzer().AnalyzeAsync(Turns.Opening("Book a repair"), Ct);

        analysis.Confidence.ShouldBe(1);
        analysis.Fields.ShouldBe([new ExtractedField("customer.name", "Robin Example", 0)]);
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _model.Returns(Json(Intent.BookRepair));

        await Should.ThrowAsync<OperationCanceledException>(() => Analyzer().AnalyzeAsync(Turns.Opening("Book a repair"), cancelled.Token));
    }

    [Fact]
    public async Task The_service_error_message_never_leaves_the_pipeline()
    {
        _model.Throws(new InvalidOperationException($"upstream echoed: {Marker}"));
        var client = ModelClients.WithTelemetry(_model);

        var error = await Should.ThrowAsync<ModelCallException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, Marker)], cancellationToken: Ct));

        error.Message.ShouldNotContain("Jordan");
        error.ErrorType.ShouldBe(nameof(InvalidOperationException));
        error.InnerException.ShouldBeNull();
    }

    private ChatTurnAnalyzer Analyzer() =>
        new(new TenantChatClient(ModelClients.WithTelemetry(_model), Northside), Northside, _logs.CreateLogger("test") as ILogger<ChatTurnAnalyzer> ?? new Logger<ChatTurnAnalyzer>(_logs));

    private static string Json(Intent intent) =>
        JsonSerializer.Serialize(new { intent = intent.ToString(), confidence = 0.9, fields = Array.Empty<object>() });

    private sealed class FakeResponse(int status) : PipelineResponse
    {
        public override int Status => status;

        public override string ReasonPhrase => "status";

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => BinaryData.FromString("");

        protected override PipelineResponseHeaders HeadersCore => throw new NotSupportedException();

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => new(Content);

        public override void Dispose()
        {
        }
    }
}
