namespace Skeleton.Core.Conversation;

// Every fixed reply the assistant sends. The wording is each tenant's own, from its settings:
// the model never writes what the customer reads.
public enum FixedReply
{
    Greeting,
    Disclosure,
    PriceRefusal,
    Hours,
    OffTopic,
    Clarify,
    Confirmation,
}

public sealed class ReplyCatalog
{
    public const int MaxLength = 1_000;

    private readonly Dictionary<FixedReply, string> _replies;

    private ReplyCatalog(Dictionary<FixedReply, string> replies) => _replies = replies;

    public string this[FixedReply reply] => _replies[reply];

    // From settings keyed by SettingName ("priceRefusal"). Every reply is required, so a
    // tenant can't be onboarded with a gap the assistant would fill some other way.
    public static ReplyCatalog Create(IReadOnlyDictionary<string, string> replies)
    {
        ArgumentNullException.ThrowIfNull(replies);
        var catalog = new Dictionary<FixedReply, string>();
        foreach (var reply in Enum.GetValues<FixedReply>())
        {
            var name = SettingName(reply);
            if (!replies.TryGetValue(name, out var text) || string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
            {
                throw new ArgumentException($"The reply '{name}' must be 1 to {MaxLength} characters.", nameof(replies));
            }

            catalog[reply] = text.Trim();
        }

        var unknown = replies.Keys.Except(Enum.GetValues<FixedReply>().Select(SettingName), StringComparer.Ordinal).FirstOrDefault();
        return unknown is null ? new ReplyCatalog(catalog) : throw new ArgumentException($"There is no reply named '{unknown}'.", nameof(replies));
    }

    public static string SettingName(FixedReply reply)
    {
        var name = reply.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
