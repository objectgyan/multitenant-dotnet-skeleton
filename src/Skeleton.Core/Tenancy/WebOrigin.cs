using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Skeleton.Core.Tenancy;

// A web origin as browsers send it in the Origin header: scheme, host and port only.
// Allowlists and requests are compared in this normalized form.
public static class WebOrigin
{
    // "https://WWW.Example.com:443" -> "https://www.example.com". HTTPS only, except plain
    // HTTP on localhost for local development. No path, query, fragment or user info.
    public static bool TryNormalize([NotNullWhen(true)] string? value, [NotNullWhen(true)] out string? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Host.Length == 0)
        {
            return false;
        }

        var secure = uri.Scheme == Uri.UriSchemeHttps;
        var local = uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || uri.Host == "localhost");
        if (!secure && !local)
        {
            return false;
        }

        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        origin = $"{uri.Scheme}://{uri.IdnHost.ToLowerInvariant()}{port}";
        return true;
    }

    // A local development origin: localhost or a loopback address, over HTTP or HTTPS.
    public static bool IsLoopback(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host == "localhost");
}
