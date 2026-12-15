using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Api.Chat;

// Every request to a session must present that session's token. In order:
// 1. a valid token: our signature, our audience and issuer, not expired;
// 2. the token's session is the one in the URL;
// 3. the token's tenant still exists and the session belongs to it;
// 4. the session is younger than ChatSession.MaxAge, so refreshing can't keep it alive forever;
// 5. a browser Origin, if sent, is allowed for that tenant under the OriginPolicy.
// Only then is the TenantContext set, from the token's tenant, once. Any mismatch is
// rejected and logged as a security event.
internal sealed class ChatSessionFilter : IEndpointFilter
{
    private const string BearerPrefix = "Bearer ";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger(SecurityEvents.Category);
        var cancellationToken = http.RequestAborted;

        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.Ordinal))
        {
            SecurityEvents.TokenRejected(log, "Missing");
            return ChatProblems.Unauthorized();
        }

        var check = await services.GetRequiredService<SessionTokenService>().ValidateAsync(header[BearerPrefix.Length..].Trim());
        if (!check.IsValid)
        {
            SecurityEvents.TokenRejected(log, check.Problem!.Value.ToString());
            return ChatProblems.Unauthorized();
        }

        var origin = http.Request.Headers.Origin.ToString();
        Guid? requested = Guid.TryParse(http.GetRouteValue("sessionId")?.ToString(), out var routeSession) ? routeSession : null;

        IResult Reject(string reason)
        {
            SecurityEvents.SessionMismatch(log, reason, check.TenantId.Value, check.SessionId, requested, SecurityEvents.Loggable(origin));
            return ChatProblems.Forbidden();
        }

        if (requested != check.SessionId)
        {
            return Reject("OtherSession");
        }

        var tenant = new TenantContext(check.TenantId);
        var record = await services.GetRequiredService<ITenantDirectory>().FindAsync(check.TenantId, cancellationToken);
        if (record is null)
        {
            return Reject("UnknownTenant");
        }

        var session = await services.GetRequiredService<IChatSessionRegistry>().FindAsync(tenant, check.SessionId, cancellationToken);
        if (session is null)
        {
            return Reject("UnknownSession");
        }

        if (session.HasExpired(services.GetRequiredService<TimeProvider>().GetUtcNow()))
        {
            SecurityEvents.SessionExpired(log, check.TenantId.Value, check.SessionId);
            return ChatProblems.Unauthorized();
        }

        if (origin.Length > 0 && !services.GetRequiredService<OriginPolicy>().Allows(record.WebChat, origin))
        {
            return Reject("OriginNotAllowed");
        }

        services.GetRequiredService<TenantContextHolder>().Set(tenant);
        return await next(context);
    }
}
