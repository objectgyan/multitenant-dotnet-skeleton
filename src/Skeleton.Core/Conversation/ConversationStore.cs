using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Skeleton.Core.Tenancy;

namespace Skeleton.Core.Conversation;

public enum Speaker
{
    Customer,
    Assistant,
}

public sealed record TranscriptEntry(Speaker Speaker, string Text);

public sealed record ConversationSnapshot(BookingState State, IReadOnlyList<TranscriptEntry> Turns);

// A session's booking state and transcript, always read and written as one tenant.
public interface IConversationStore
{
    // Null when the session doesn't exist for this tenant.
    Task<ConversationSnapshot?> LoadAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken);

    // Appends lines and saves the new state only if the session still has expectedTurnCount
    // lines (optimistic concurrency). False when another request got there first.
    Task<bool> AppendAsync(
        TenantContext tenant, Guid sessionId, int expectedTurnCount, BookingState state, IReadOnlyList<TranscriptEntry> lines, CancellationToken cancellationToken);
}

// The booking state as stored: a small JSON document, versioned so it can change shape.
public static class BookingStateJson
{
    private const int Version = 1;

    public static string Serialize(BookingState state) =>
        JsonSerializer.Serialize(new Stored(Version, state.Phase, state.Values, state.Pending, state.UnclearTurns), StateJson.Default.Stored);

    public static BookingState Deserialize(string json)
    {
        var stored = JsonSerializer.Deserialize(json, StateJson.Default.Stored) ?? throw new JsonException("The booking state is empty.");
        if (stored.V != Version)
        {
            throw new JsonException($"Booking state version {stored.V} isn't supported.");
        }

        return new BookingState(
            stored.Phase,
            ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, stored.Values ?? new Dictionary<string, string>()),
            stored.Pending,
            stored.UnclearTurns);
    }

    internal sealed record Stored(int V, BookingPhase Phase, IReadOnlyDictionary<string, string>? Values, string? Pending, int UnclearTurns);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(BookingStateJson.Stored))]
internal sealed partial class StateJson : JsonSerializerContext;
