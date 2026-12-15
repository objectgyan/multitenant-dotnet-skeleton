using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Microsoft.Extensions.AI;

namespace Skeleton.AI.Tests;

// Serial: the listeners see every span and measurement in the process.
[Collection(nameof(TelemetryCollection))]
public sealed class ModelTelemetryTests
{
    private const string Marker = "Jordan Sample 416-555-0147";

    private static readonly TenantContext Northside = new(TenantId.Parse("shop-northside"));
    private static readonly TenantContext Harbour = new(TenantId.Parse("shop-harbour"));

    [Fact]
    public async Task Every_call_is_tagged_with_its_tenant_and_counts_tokens_for_it()
    {
        using var capture = new TelemetryCapture();
        var model = new FakeChatClient();
        model.Returns(Json).Returns(Json).Returns(Json);
        var analyzers = new ChatTurnAnalyzers(ModelClients.WithTelemetry(model), new CollectingLoggerFactory());

        await analyzers.For(Northside).AnalyzeAsync(Turns.Opening("Book a repair please"), Ct);
        await analyzers.For(Northside).AnalyzeAsync(Turns.Opening("For my road bike"), Ct);
        await analyzers.For(Harbour).AnalyzeAsync(Turns.Opening("Book a repair please"), Ct);

        var calls = capture.Activities.Where(activity => activity.OperationName == TenantChatClient.ActivityName).ToList();
        calls.Count(call => Equals(call.GetTagItem(ModelTelemetry.TenantTag), "shop-northside")).ShouldBe(2);
        calls.Count(call => Equals(call.GetTagItem(ModelTelemetry.TenantTag), "shop-harbour")).ShouldBe(1);

        // The gen_ai span from the OpenTelemetry layer runs inside the tenant's span.
        var chats = capture.Activities.Where(activity => activity.Source.Name == ModelTelemetry.SourceName && activity.OperationName != TenantChatClient.ActivityName).ToList();
        chats.Count.ShouldBe(3);
        chats.ShouldAllBe(chat => calls.Any(call => call.SpanId == chat.ParentSpanId));

        Sum(capture, ModelTelemetry.TokensMetric, "shop-northside", "input").ShouldBe(2400);
        Sum(capture, ModelTelemetry.TokensMetric, "shop-northside", "output").ShouldBe(160);
        Sum(capture, ModelTelemetry.TokensMetric, "shop-harbour", "input").ShouldBe(1200);
        capture.Of(ModelTelemetry.CallsMetric, "shop-northside").Sum(measurement => measurement.Value).ShouldBe(2);
        capture.Of(ModelTelemetry.CallsMetric, "shop-harbour").ShouldAllBe(measurement => Equals(measurement.Tag(ModelTelemetry.OutcomeTag), "ok"));
        capture.Of(ModelTelemetry.DurationMetric, "shop-harbour").Count().ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_call_is_counted_as_failed_with_its_error_type_only()
    {
        using var capture = new TelemetryCapture();
        var model = new FakeChatClient();
        model.Throws(new InvalidOperationException($"upstream echoed: {Marker}"));
        var analyzers = new ChatTurnAnalyzers(ModelClients.WithTelemetry(model), new CollectingLoggerFactory());

        await analyzers.For(Northside).AnalyzeAsync(Turns.Opening(Marker), Ct);

        var call = capture.Activities.Single(activity => activity.OperationName == TenantChatClient.ActivityName);
        call.GetTagItem(ModelTelemetry.OutcomeTag).ShouldBe("failed");
        call.GetTagItem(ModelTelemetry.ErrorTypeTag).ShouldBe(nameof(InvalidOperationException));
        capture.Of(ModelTelemetry.CallsMetric, "shop-northside").Single().Tag(ModelTelemetry.OutcomeTag).ShouldBe("failed");
        capture.Everything().ShouldNotContain("Jordan");
    }

    // No message content in traces or metrics, even when the standard switch
    // for capturing gen_ai content is turned on in the environment.
    [Fact]
    public async Task No_message_content_reaches_traces_or_metrics_even_with_the_capture_switch_on()
    {
        const string Switch = "OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT";
        var previous = Environment.GetEnvironmentVariable(Switch);
        Environment.SetEnvironmentVariable(Switch, "true");
        try
        {
            using var capture = new TelemetryCapture();
            var model = new FakeChatClient();
            model.Returns($$"""{ "intent": "BookRepair", "confidence": 0.9, "fields": [ { "path": "customer.name", "value": "{{Marker}}", "confidence": 0.9 } ] }""");
            var logs = new CollectingLoggerFactory();
            var analyzers = new ChatTurnAnalyzers(ModelClients.WithTelemetry(model, logs), logs);

            await analyzers.For(Northside).AnalyzeAsync(Turns.Opening($"Hi, I'm {Marker}"), Ct);

            capture.Activities.ShouldNotBeEmpty();
            var everything = capture.Everything();
            everything.ShouldNotContain("Jordan");
            everything.ShouldNotContain("416-555-0147");
            everything.ShouldNotContain("customer.name");
            logs.Lines.ShouldAllBe(line => !line.Message.Contains("Jordan") && !line.Message.Contains("416-555-0147"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Switch, previous);
        }
    }

    [Fact]
    public async Task Streaming_calls_are_tagged_and_metered_too()
    {
        using var capture = new TelemetryCapture();
        var model = new FakeChatClient();
        model.Returns(Json);
        using var client = new TenantChatClient(model, Harbour);

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Book a repair please")], cancellationToken: Ct))
        {
            update.ShouldNotBeNull();
        }

        capture.Activities.Single(activity => activity.OperationName == TenantChatClient.ActivityName)
            .GetTagItem(ModelTelemetry.TenantTag).ShouldBe("shop-harbour");
        Sum(capture, ModelTelemetry.TokensMetric, "shop-harbour", "output").ShouldBe(80);
    }

    [Fact]
    public void A_tenant_layer_needs_a_tenant() =>
        Should.Throw<ArgumentNullException>(() => new TenantChatClient(new FakeChatClient(), null!));

    private const string Json = """{ "intent": "BookRepair", "confidence": 0.9, "fields": [] }""";

    private static double Sum(TelemetryCapture capture, string metric, string tenant, string type) =>
        capture.Of(metric, tenant).Where(measurement => Equals(measurement.Tag(ModelTelemetry.TokenTypeTag), type)).Sum(measurement => measurement.Value);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

[CollectionDefinition(nameof(TelemetryCollection), DisableParallelization = true)]
public sealed class TelemetryCollection;
