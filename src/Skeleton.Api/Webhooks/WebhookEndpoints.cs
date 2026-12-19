using Skeleton.Api.Chat;
using Skeleton.Core.Webhooks;

namespace Skeleton.Api.Webhooks;

// Events from a tenant's workshop system (README checkpoint 13). The tenant is resolved once, from
// the endpoint ID in the URL and that tenant's own signing key (WorkshopWebhookGate); nothing in
// the body can name or change it. A valid event is queued for the worker as that tenant and
// applied later, so the endpoint stays fast and a burst from one tenant only grows that tenant's
// queue, up to its limit.
//
// Every refusal of the caller is the same bare 401, whatever the check, with the reason in the
// security log, so probing tells an outsider nothing about which endpoints exist.
public static class WebhookEndpoints
{
    public const string Path = "/v1/webhooks/workshop/{endpointId}";

    public static IEndpointRouteBuilder MapWorkshopWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleAsync).RequireRateLimiting(ChatRequestLimits.WebhooksPolicy);
        return app;
    }

    private static async Task<IResult> HandleAsync(
        string endpointId,
        HttpContext http,
        WorkshopWebhookGate gate,
        IWebhookInbox inbox,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var log = loggers.CreateLogger(SecurityEvents.Category);

        // The raw bytes, because the signature is over them; capped before anything is checked.
        if (await ReadBodyAsync(http.Request, cancellationToken) is not { } body)
        {
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Payload too large");
        }

        var check = await gate.CheckAsync(endpointId, http.Request.Headers[WebhookSignature.Header].ToString(), body, cancellationToken);
        if (check.Rejection == WebhookRejection.MalformedEvent)
        {
            SecurityEvents.WebhookRejected(log, check.Rejection.Value, SecurityEvents.LoggableEndpoint(endpointId));
            return ChatProblems.BadRequest($"The body must be a {WorkshopEvent.BookingConfirmed} event.");
        }

        if (check is not { Tenant: { } tenant, Event: { } workshopEvent })
        {
            SecurityEvents.WebhookRejected(log, check.Rejection!.Value, SecurityEvents.LoggableEndpoint(endpointId));
            return ChatProblems.Unauthorized();
        }

        var outcome = await inbox.EnqueueAsync(tenant, workshopEvent, time.GetUtcNow(), cancellationToken);
        if (outcome == WebhookEnqueueOutcome.Full)
        {
            SecurityEvents.WebhookQueueFull(log, tenant.TenantId.Value);
            return ChatProblems.TooManyRequests(TimeSpan.FromMinutes(1));
        }

        // A duplicate gets the same answer as the first delivery: it was received, once.
        return Results.Accepted();
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > WorkshopEvent.MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > WorkshopEvent.MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
