using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Skeleton.Core.Conversation;

namespace Skeleton.AI;

// What the model returns, as the JSON schema it's held to. Kept apart from TurnAnalysis so code
// checks and bounds every value before the state machine sees it.
[Description("The analysis of the customer's latest message.")]
public sealed record TurnAnalysisOutput(
    [property: Description("What the customer wants with this message.")] Intent Intent,
    [property: Description("How sure you are of the intent, from 0 to 1.")] double Confidence,
    [property: Description("Values the latest message states, by field path from the form.")] IReadOnlyList<FieldOutput>? Fields)
{
    public const int MaxFields = 20;
    public const int MaxPathLength = 100;
    public const int MaxValueLength = ConversationPipeline.MaxMessageLength;

    // Used when the call fails or its output can't be read: the state machine treats the turn
    // as unclear and asks again.
    public static TurnAnalysis Unusable { get; } = new(Intent.Unknown, 0, []);

    public TurnAnalysis ToTurnAnalysis()
    {
        var fields = (Fields ?? [])
            .Where(field => field is not null
                && !string.IsNullOrWhiteSpace(field.Path)
                && !string.IsNullOrWhiteSpace(field.Value)
                && field.Path.Length <= MaxPathLength
                && field.Value.Length <= MaxValueLength)
            .Take(MaxFields)
            .Select(field => new ExtractedField(field.Path.Trim(), field.Value.Trim(), Bounded(field.Confidence)))
            .ToList();

        return new TurnAnalysis(Enum.IsDefined(Intent) ? Intent : Intent.Unknown, Bounded(Confidence), fields);
    }

    private static double Bounded(double confidence) => double.IsFinite(confidence) ? Math.Clamp(confidence, 0, 1) : 0;
}

public sealed record FieldOutput(
    [property: Description("The field path exactly as listed in the form.")] string Path,
    [property: Description("The value in the format the field asks for.")] string Value,
    [property: Description("How sure you are of this value, from 0 to 1.")] double Confidence);

// The JSON the analyzer sends and reads: camelCase, enums by name, source-generated.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TurnAnalysisOutput))]
[JsonSerializable(typeof(PromptContext))]
internal sealed partial class ModelJson : JsonSerializerContext;
