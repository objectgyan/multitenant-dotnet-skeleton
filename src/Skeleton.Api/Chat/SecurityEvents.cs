using Skeleton.Core.Tenancy;

namespace Skeleton.Api.Chat;

// Security events for rejected entries and sessions, under the "Skeleton.Security" category so
// they can be alerted on. They carry IDs, reasons and normalized origins only: never message
// text, tokens or the submitted widget key.
internal static partial class SecurityEvents
{
    public const string Category = "Skeleton.Security";

    [LoggerMessage(EventId = 4001, EventName = "TenantEntryRejected", Level = LogLevel.Warning,
        Message = "Web chat entry rejected: {Reason}, origin {Origin}")]
    public static partial void EntryRejected(ILogger logger, EntryRejection reason, string origin);

    [LoggerMessage(EventId = 4002, EventName = "SessionTokenRejected", Level = LogLevel.Warning,
        Message = "Session token rejected: {Reason}")]
    public static partial void TokenRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 4003, EventName = "SessionMismatch", Level = LogLevel.Warning,
        Message = "Session request rejected: {Reason}, tenant {TenantId}, token session {TokenSessionId}, requested session {RequestedSessionId}, origin {Origin}")]
    public static partial void SessionMismatch(
        ILogger logger, string reason, string tenantId, Guid tokenSessionId, Guid? requestedSessionId, string origin);

    [LoggerMessage(EventId = 4004, EventName = "SessionExpired", Level = LogLevel.Warning,
        Message = "Session past its maximum age: tenant {TenantId}, session {SessionId}")]
    public static partial void SessionExpired(ILogger logger, string tenantId, Guid sessionId);

    [LoggerMessage(EventId = 4005, EventName = "RequestRateLimited", Level = LogLevel.Warning,
        Message = "Chat request over its rate limit: policy {Policy}")]
    public static partial void RateLimited(ILogger logger, string policy);

    // The origin as logged: normalized, or a placeholder when it isn't a valid origin, so a
    // crafted header can't put arbitrary text in the log.
    public static string Loggable(string? origin) =>
        string.IsNullOrEmpty(origin) ? "(none)" : WebOrigin.TryNormalize(origin, out var normalized) ? normalized : "(invalid)";
}
