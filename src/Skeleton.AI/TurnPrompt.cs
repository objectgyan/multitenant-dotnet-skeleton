using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Skeleton.Core.Conversation;

namespace Skeleton.AI;

// Builds the messages for one turn. The instructions (Prompts/turn-analysis.md) are the same for
// every tenant and session. Everything about this turn goes in one JSON message: the form, this
// session's collected values, its recent lines and the new message. Nothing from other sessions
// or tenants, and no tenant ID. JSON keeps customer text in string values, so it can't pass
// itself off as part of the structure.
public static class TurnPrompt
{
    public const string ResourceName = "Skeleton.AI.Prompts.turn-analysis.md";

    public static string Instructions { get; } = LoadInstructions();

    // "turn-analysis@<first 12 hex of SHA-256>": tags traces and the eval report, so a result
    // can be tied to the prompt that produced it.
    public static string Version { get; } =
        "turn-analysis@" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Instructions)))[..12];

    public static IReadOnlyList<ChatMessage> Build(AnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return
        [
            new ChatMessage(ChatRole.System, Instructions),
            new ChatMessage(ChatRole.User, JsonSerializer.Serialize(Context(request), ModelJson.Default.PromptContext)),
        ];
    }

    internal static PromptContext Context(AnalysisRequest request) => new(
        [.. request.Form.Fields.Select(field => new FieldContext(field.Path, field.Format, field.Question, field.Options.Count == 0 ? null : field.Options))],
        request.State.Values,
        request.State.Pending,
        [.. request.History.Select(entry => new HistoryLine(entry.Speaker.ToString(), entry.Text))],
        request.Message);

    private static string LoadInstructions()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The prompt resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed record PromptContext(
    IReadOnlyList<FieldContext> Form,
    IReadOnlyDictionary<string, string> Collected,
    string? PendingQuestion,
    IReadOnlyList<HistoryLine> RecentConversation,
    string Message);

internal sealed record FieldContext(string Path, string Format, string Question, IReadOnlyList<string>? Options);

internal sealed record HistoryLine(string Speaker, string Text);
