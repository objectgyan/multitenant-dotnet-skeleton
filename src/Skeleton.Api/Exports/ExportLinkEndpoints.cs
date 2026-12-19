using Skeleton.Api.Chat;
using Skeleton.Core.Exports;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Api.Exports;

// Downloads through a signed, expiring export link (README checkpoint 14). A link is another
// entry point, so it's checked like one, at download time and every time:
// 1. the token is ours, unaltered, for an export, and not expired (ExportLinkService);
// 2. the tenant it names still exists;
// 3. only then is the TenantContext set, from the token's tenant, once;
// 4. the export is found as that tenant (filter and row-level security), so an export ID that
//    belongs to another tenant is never found, however validly the link is signed;
// 5. the file is read from that tenant's container, at the path stored with the export; the link
//    never names a path.
// A deleted or purged export ends every link to it. Any failure is the same bare 404, with the
// reason in the security log.
//
// A GET never changes state: mail scanners open links, so the download records nothing.
public static class ExportLinkEndpoints
{
    public const string Path = "/v1/exports/{token}";

    public static IEndpointRouteBuilder MapExportLinks(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, DownloadAsync);
        return app;
    }

    private static async Task<IResult> DownloadAsync(
        string token,
        HttpContext http,
        ExportLinkService links,
        ITenantDirectory directory,
        TenantContextHolder holder,
        IBookingExports exports,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var log = loggers.CreateLogger(SecurityEvents.Category);
        var check = links.Validate(token);
        if (!check.IsValid)
        {
            SecurityEvents.ExportLinkRejected(log, check.Problem!.Value.ToString(), "(none)", Guid.Empty);
            return NotFound();
        }

        IResult Reject(string reason)
        {
            SecurityEvents.ExportLinkRejected(log, reason, check.Tenant.Value, check.ExportId);
            return NotFound();
        }

        if (await directory.FindAsync(check.Tenant, cancellationToken) is null)
        {
            return Reject("UnknownTenant");
        }

        var tenant = new TenantContext(check.Tenant);
        holder.Set(tenant);

        if (await exports.FindAsync(tenant, check.ExportId, cancellationToken) is not { } export)
        {
            return Reject("UnknownExport");
        }

        if (http.RequestServices.GetService<ITenantFileStore>() is not { } files)
        {
            return Reject("NoFileStore");
        }

        if (await files.OpenReadAsync(tenant, export.Path, cancellationToken) is not { } content)
        {
            return Reject("MissingFile");
        }

        // A personal-data download: never cached, never sniffed, and the link isn't passed on.
        var headers = http.Response.Headers;
        headers.CacheControl = "no-store, private";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        return Results.Stream(content, "text/csv; charset=utf-8", export.FileName);
    }

    private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found");
}
