using Skeleton.Infrastructure.Data;

namespace Skeleton.Infrastructure.Tenancy;

// Two fictional bike shops, seeded in Development and used by the tests and evals. Synthetic:
// the names, domains and phone numbers are made up (example.com domains, 555 numbers).
public static class DevelopmentTenants
{
    public static TenantSettingsDocument Northside => Shop(
        "shop-northside",
        "Northside Cycles",
        "pk_test_northside00000000001",
        "wh_test_northside0000000001",
        "northside.example.com",
        "Monday to Friday 9 to 6, Saturday 10 to 4. Closed Sunday.",
        "613-555-0142");

    public static TenantSettingsDocument Harbour => Shop(
        "shop-harbour",
        "Harbour Bike Works",
        "pk_test_harbour000000000001",
        "wh_test_harbour00000000001",
        "harbourbikes.example.com",
        "Tuesday to Saturday 10 to 7. Closed Sunday and Monday.",
        "902-555-0188");

    public static IReadOnlyList<TenantSettingsDocument> All => [Northside, Harbour];

    private static TenantSettingsDocument Shop(string id, string name, string key, string webhookEndpoint, string domain, string hours, string phone) => new()
    {
        TenantId = id,
        DisplayName = name,
        WebChat = new TenantSettingsDocument.WebChatSettings
        {
            PublicKey = key,
            AllowedOrigins = [$"https://www.{domain}"],
        },
        Webhooks = new TenantSettingsDocument.WebhookSettings { EndpointId = webhookEndpoint },
        Replies = new Dictionary<string, string>
        {
            ["greeting"] = $"Hi, welcome to {name}. Want to book a repair?",
            ["disclosure"] = $"I'm an AI assistant taking repair bookings for {name}. A mechanic confirms every booking.",
            ["priceRefusal"] = "A mechanic will give you a price once they've looked at the bike.",
            ["hours"] = $"We're open {hours}",
            ["offTopic"] = "I can help you book a repair or service.",
            ["clarify"] = "Sorry, I didn't catch that. Would you like to book a repair?",
            ["confirmation"] = $"Thanks, your booking request is in. The shop will email you to confirm, or call {phone}.",
        },
    };
}
