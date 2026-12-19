using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Skeleton.Core.Webhooks;

namespace Skeleton.Api.Chat;

// Cheap request limits in front of the chat and webhook endpoints, as defence in depth: messages
// per session, session starts per client address and webhook calls per endpoint. They're per
// replica, so they cap bursts rather than guarantee anything across replicas; the tenant's token
// budget (TenantTokenBudgetClient) and webhook queue limit (WebhookLimits) are the guarantees.
// They run before ChatSessionFilter and the webhook gate, so they never read the tenant: the
// session and endpoint IDs come from the route, unchecked, and the address from the connection
// (after forwarded headers). A rejection is the same content-free 429 the budget gives.
//
// "RateLimits": { "MessagesPerMinutePerSession": 20, "SessionStartsPerMinutePerIp": 30,
//                 "WebhookCallsPerMinutePerEndpoint": 600 }
public static class ChatRequestLimits
{
    public const string Section = "RateLimits";
    public const string MessagesPolicy = "chat-messages";
    public const string StartsPolicy = "chat-starts";
    public const string WebhooksPolicy = "webhooks";

    public const int DefaultMessagesPerMinutePerSession = 20;
    public const int DefaultSessionStartsPerMinutePerIp = 30;
    public const int DefaultWebhookCallsPerMinutePerEndpoint = 600;

    public static IServiceCollection AddChatRequestLimits(this IServiceCollection services, IConfiguration configuration)
    {
        var messages = Limit(configuration, "MessagesPerMinutePerSession", DefaultMessagesPerMinutePerSession);
        var starts = Limit(configuration, "SessionStartsPerMinutePerIp", DefaultSessionStartsPerMinutePerIp);
        var webhooks = Limit(configuration, "WebhookCallsPerMinutePerEndpoint", DefaultWebhookCallsPerMinutePerEndpoint);

        return services.AddRateLimiter(options =>
        {
            options.AddPolicy(MessagesPolicy, http =>
                RateLimitPartition.GetFixedWindowLimiter(SessionKey(http), _ => PerMinute(messages)));
            options.AddPolicy(StartsPolicy, http =>
                RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => PerMinute(starts)));
            options.AddPolicy(WebhooksPolicy, http =>
                RateLimitPartition.GetFixedWindowLimiter(EndpointKey(http), _ => PerMinute(webhooks)));

            options.OnRejected = (context, cancellationToken) =>
            {
                var http = context.HttpContext;
                var policy = http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName ?? "unknown";
                SecurityEvents.RateLimited(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(SecurityEvents.Category), policy);

                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1);
                return new ValueTask(ChatProblems.TooManyRequests(retryAfter).ExecuteAsync(http));
            };
        });
    }

    // The session as a GUID in one canonical form: the route accepts any GUID format or case, and
    // each spelling of the same session must count against the same limit.
    private static string SessionKey(HttpContext http) =>
        Guid.TryParse(http.GetRouteValue("sessionId")?.ToString(), out var session) ? session.ToString("N") : "invalid";

    // Malformed endpoint IDs share one partition, so made-up IDs can't each get a fresh limit.
    private static string EndpointKey(HttpContext http) =>
        http.GetRouteValue("endpointId")?.ToString() is { } endpoint && WebhookEntry.IsEndpointId(endpoint) ? endpoint : "invalid";

    private static FixedWindowRateLimiterOptions PerMinute(int permits) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
    };

    // Errors name the setting, never its value.
    private static int Limit(IConfiguration configuration, string name, int fallback)
    {
        var value = configuration[$"{Section}:{name}"];
        if (string.IsNullOrEmpty(value))
        {
            return fallback;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= 10_000
            ? limit
            : throw new InvalidOperationException($"{Section}:{name} must be a whole number from 1 to 10,000.");
    }
}
