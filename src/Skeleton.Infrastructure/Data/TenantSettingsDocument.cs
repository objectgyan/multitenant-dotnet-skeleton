using System.Text.Json;
using System.Text.Json.Serialization;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// A tenant's settings as stored (tenant_settings.settings), versioned: every change is a new row.
//
// {
//   "tenantId": "shop-northside",
//   "displayName": "Northside Cycles",
//   "webChat": { "publicKey": "pk_test_...", "allowedOrigins": ["https://www.northside.example.com"] },
//   "replies": { "greeting": "...", "disclosure": "...", "priceRefusal": "...", ... }
// }
public sealed class TenantSettingsDocument
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string TenantId { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public WebChatSettings WebChat { get; set; } = new();

    public Dictionary<string, string> Replies { get; set; } = [];

    public static TenantSettingsDocument Parse(string json) =>
        JsonSerializer.Deserialize<TenantSettingsDocument>(json, Json) ?? throw new JsonException("The tenant settings are empty.");

    // Canonical: replies in key order, so the same settings always give the same JSON, whatever
    // order jsonb hands them back in.
    public string ToJson() => JsonSerializer.Serialize(
        new TenantSettingsDocument
        {
            TenantId = TenantId,
            DisplayName = DisplayName,
            WebChat = WebChat,
            Replies = Replies.OrderBy(reply => reply.Key, StringComparer.Ordinal).ToDictionary(),
        },
        Json);

    // Validates everything: a document that doesn't make a valid profile is never stored or used.
    public TenantProfile ToProfile()
    {
        var record = new TenantRecord(
            Core.Tenancy.TenantId.Parse(TenantId),
            DisplayName,
            new WebChatEntry(WebChat.PublicKey, WebChat.AllowedOrigins));
        return new TenantProfile(record, ReplyCatalog.Create(Replies));
    }

    public sealed class WebChatSettings
    {
        public string PublicKey { get; set; } = "";

        public List<string> AllowedOrigins { get; set; } = [];
    }
}

// A tenant's stored settings, read as that tenant.
public interface ITenantSettingsSource
{
    Task<TenantSettingsDocument?> LoadSettingsAsync(TenantContext tenant, CancellationToken cancellationToken);
}
