using System.Globalization;
using Skeleton.Core.Conversation;
using Skeleton.Core.Idempotency;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Api.Chat;

public sealed record StartSessionRequest(string? PublicKey);

public sealed record StartSessionResponse(Guid SessionId, string Token, DateTimeOffset ExpiresAt, string ShopName, string Greeting, string Disclosure);

public sealed record SendMessageRequest(string? Text);

public sealed record SendMessageResponse(string Reply, string State, string Token, DateTimeOffset ExpiresAt);

public sealed record SessionTurn(string Speaker, string Text);

public sealed record SessionResponse(Guid SessionId, string ShopName, string State, IReadOnlyList<SessionTurn> Turns, string Token, DateTimeOffset ExpiresAt);

// The web chat API. Starting a session resolves the tenant from the widget key and Origin;
// every other session request passes ChatSessionFilter first. Browsers call these from the
// tenant's site, so they allow any origin through CORS: the tokens are bearer tokens (no
// cookies), and the entry and session checks enforce each tenant's origin allowlist.
public static class ChatSessionEndpoints
{
    public const string CorsPolicy = "WebChat";

    public static RouteGroupBuilder MapChatSessions(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/chat/sessions", StartAsync).RequireCors(CorsPolicy).RequireRateLimiting(ChatRequestLimits.StartsPolicy);

        var session = app.MapGroup("/v1/chat/sessions/{sessionId:guid}").AddEndpointFilter<ChatSessionFilter>().RequireCors(CorsPolicy);
        session.MapGet("", GetAsync);
        session.MapPost("/messages", SendAsync).RequireRateLimiting(ChatRequestLimits.MessagesPolicy);
        return session;
    }

    // A rejected entry creates nothing: no session, no token.
    private static async Task<IResult> StartAsync(
        StartSessionRequest? body,
        HttpContext http,
        TenantResolver resolver,
        TenantContextHolder holder,
        IChatSessionRegistry sessions,
        ChatConversation conversations,
        SessionTokenService tokens,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var origin = http.Request.Headers.Origin.ToString();
        var resolution = await resolver.ResolveWebChatAsync(body?.PublicKey, origin, cancellationToken);

        if (resolution.Tenant is not { } tenant)
        {
            SecurityEvents.EntryRejected(loggers.CreateLogger(SecurityEvents.Category), resolution.Rejection!.Value, SecurityEvents.Loggable(origin));
            return ChatProblems.Forbidden();
        }

        var context = new TenantContext(tenant.Id);
        holder.Set(context);

        var profile = await conversations.ProfileAsync(context, cancellationToken);
        var session = await sessions.CreateAsync(context, cancellationToken);
        await conversations.StartAsync(context, session.Id, cancellationToken);

        var issued = tokens.Issue(context, session.Id);
        return Results.Created(
            $"/v1/chat/sessions/{session.Id:D}",
            new StartSessionResponse(
                session.Id,
                issued.Token,
                issued.ExpiresAt,
                profile.Record.DisplayName,
                profile.Replies[FixedReply.Greeting],
                profile.Replies[FixedReply.Disclosure]));
    }

    // The transcript so far, after a page reload. A GET never changes state; refreshing the
    // token doesn't either.
    //
    // Endpoint parameters are bound before endpoint filters run, so handlers take the holder and
    // read Current, which ChatSessionFilter has set by the time the body runs.
    private static async Task<IResult> GetAsync(
        Guid sessionId, TenantContextHolder holder, ChatConversation conversations, SessionTokenService tokens, CancellationToken cancellationToken)
    {
        var tenant = holder.Current;
        var view = await conversations.ViewAsync(tenant, sessionId, cancellationToken);
        var issued = tokens.Issue(tenant, sessionId);

        return Results.Ok(new SessionResponse(
            sessionId,
            view.Profile.Record.DisplayName,
            Camel(view.State.Phase.ToString()),
            [.. view.Turns.Select(turn => new SessionTurn(Camel(turn.Speaker.ToString()), turn.Text))],
            issued.Token,
            issued.ExpiresAt));
    }

    // A message may carry an Idempotency-Key (README checkpoint 15), so a client that lost the
    // response can send it again safely: the same key with the same text replays the first reply,
    // with a fresh token, and the model isn't called again; the same key with different text, or
    // for another session, gets 422. Keys are this tenant's own: another tenant using the same key
    // is never seen. Only a reply is stored; a refused or conflicting send frees the key again.
    private static async Task<IResult> SendAsync(
        Guid sessionId,
        SendMessageRequest? body,
        HttpContext http,
        TenantContextHolder holder,
        ChatConversation conversations,
        SessionTokenService tokens,
        IIdempotencyStore idempotency,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var tenant = holder.Current;

        if (string.IsNullOrWhiteSpace(body?.Text) || body.Text.Length > ConversationPipeline.MaxMessageLength)
        {
            return ChatProblems.BadRequest($"text must be 1 to {ConversationPipeline.MaxMessageLength:N0} characters.");
        }

        string? key = null;
        if (http.Request.Headers.TryGetValue(IdempotencyKey.Header, out var keys))
        {
            if (keys.Count != 1 || !IdempotencyKey.IsValid(keys[0]))
            {
                return ChatProblems.BadRequest($"{IdempotencyKey.Header} must be 8 to 128 letters, digits, '.', '_', ':' or '-'.");
            }

            key = keys[0]!;
            var fingerprint = IdempotencyKey.Fingerprint(HttpMethods.Post, $"/v1/chat/sessions/{sessionId:N}/messages", body.Text);
            var claim = await idempotency.ClaimAsync(tenant, key, fingerprint, time.GetUtcNow(), cancellationToken);
            switch (claim.Kind)
            {
                case IdempotencyClaimKind.Replay:
                    http.Response.Headers[IdempotencyKey.ReplayedHeader] = "true";
                    return Reply(tenant, sessionId, claim.Result!.Reply, claim.Result.Phase, tokens);
                case IdempotencyClaimKind.InProgress:
                    return ChatProblems.Conflict("A message with this Idempotency-Key is still being handled. Send it again shortly.");
                case IdempotencyClaimKind.Mismatch:
                    SecurityEvents.IdempotencyKeyMismatch(loggers.CreateLogger(SecurityEvents.Category), tenant.TenantId.Value, sessionId);
                    return ChatProblems.UnprocessableEntity($"This {IdempotencyKey.Header} was already used for a different message.");
            }
        }

        var completed = false;
        try
        {
            // The model runs before anything is saved, so a turn the tenant's budget refused leaves no
            // trace: the message isn't recorded, and the widget can send it again after Retry-After.
            MessageOutcome outcome;
            try
            {
                outcome = await conversations.SendAsync(tenant, sessionId, body.Text, cancellationToken);
            }
            catch (TenantBudgetExceededException exceeded)
            {
                return ChatProblems.TooManyRequests(exceeded.RetryAfter);
            }
            catch (TenantBudgetUnavailableException)
            {
                return ChatProblems.Unavailable();
            }

            if (outcome.Kind == MessageOutcomeKind.Conflict)
            {
                return ChatProblems.Conflict();
            }

            var phase = Camel(outcome.Phase.ToString());
            if (key is not null)
            {
                await idempotency.CompleteAsync(tenant, key, new IdempotentResult(outcome.Reply!, phase), time.GetUtcNow(), CancellationToken.None);
                completed = true;
            }

            return Reply(tenant, sessionId, outcome.Reply!, phase, tokens);
        }
        finally
        {
            if (key is not null && !completed)
            {
                await idempotency.ReleaseAsync(tenant, key);
            }
        }
    }

    private static IResult Reply(TenantContext tenant, Guid sessionId, string reply, string phase, SessionTokenService tokens)
    {
        var issued = tokens.Issue(tenant, sessionId);
        return Results.Ok(new SendMessageResponse(reply, phase, issued.Token, issued.ExpiresAt));
    }

    // "collecting" or "requested"; "customer" or "assistant".
    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}

// RFC 7807 problems that say no more than the status: a rejected caller learns nothing about
// which check failed. The reason goes to the security log instead.
internal static class ChatProblems
{
    public static IResult Unauthorized() => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");

    public static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden");

    // Only for the shape of the request, never for a tenant or session check.
    public static IResult BadRequest(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: detail);

    public static IResult Conflict(string detail = "Another message for this session was being saved. Send it again.") =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Conflict", detail: detail);

    // About this tenant's own earlier request only: keys are per tenant.
    public static IResult UnprocessableEntity(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Unprocessable request", detail: detail);

    // The tenant's token budget or a request limit. Says when to try again and nothing else: not
    // the budget, not the usage, not which limit.
    public static IResult TooManyRequests(TimeSpan retryAfter) =>
        new RetryAfter(Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many requests"), retryAfter);

    // The token budget couldn't be checked, so the model wasn't called (fail closed).
    public static IResult Unavailable() =>
        new RetryAfter(Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Service unavailable"), TimeSpan.FromSeconds(5));

    private sealed class RetryAfter(IResult problem, TimeSpan wait) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return problem.ExecuteAsync(httpContext);
        }
    }
}
