using System.Text.Json;
using System.Text.Json.Serialization;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;

namespace Skeleton.Infrastructure.Data;

// A tenant's settings as stored (tenant_settings.settings), versioned: every change is a new row.
//
// {
//   "tenantId": "shop-northside",
//   "displayName": "Northside Cycles",
//   "webChat": { "publicKey": "pk_test_...", "allowedOrigins": ["https://www.northside.example.com"] },
//   "replies": { "greeting": "...", "disclosure": "...", "priceRefusal": "...", ... },
//   "modelBudget": { "tokensPerMinute": 15000 },
//   "webhooks": { "endpointId": "wh_test_..." }
// }
//
// modelBudget is optional: without it the platform default (ModelBudget:DefaultTokensPerMinute)
// applies. It's the tenant's own share of the shared model deployment, set by the platform when
// the tenant is set up; nothing a customer sends can change it.
//
// webhooks is optional: a tenant whose workshop system posts events gets an endpoint ID here and
// its signing key as its own Key Vault secret (tenant-<id>--webhook-signing-key), never in this
// document.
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

    public ModelBudgetSettings? ModelBudget { get; set; }

    public WebhookSettings? Webhooks { get; set; }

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
            ModelBudget = ModelBudget,
            Webhooks = Webhooks,
        },
        Json);

    // Validates everything: a document that doesn't make a valid profile is never stored or used.
    public TenantProfile ToProfile()
    {
        var record = new TenantRecord(
            Core.Tenancy.TenantId.Parse(TenantId),
            DisplayName,
            new WebChatEntry(WebChat.PublicKey, WebChat.AllowedOrigins),
            Webhooks is null ? null : new WebhookEntry(Webhooks.EndpointId));
        if (ModelBudget is { TokensPerMinute: var tokens } && !TokenBudgetLimits.IsValid(tokens))
        {
            throw new ArgumentException(
                $"modelBudget.tokensPerMinute must be {TokenBudgetLimits.MinTokensPerMinute:N0} to {TokenBudgetLimits.MaxTokensPerMinute:N0}.");
        }

        return new TenantProfile(record, ReplyCatalog.Create(Replies), ModelBudget?.TokensPerMinute);
    }

    public sealed class ModelBudgetSettings
    {
        public int TokensPerMinute { get; set; }
    }

    public sealed class WebhookSettings
    {
        public string EndpointId { get; set; } = "";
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
