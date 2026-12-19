using System.Globalization;
using Skeleton.Core.Exports;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Security;

namespace Skeleton.Api;

// "Skeleton.Api export-link --tenant <id> --day <yyyy-MM-dd> [--hours <1-24>]": makes that day's
// export for the tenant if the worker hasn't yet (the same job code, as the tenant), then prints
// a signed download link to it, and exits. For whoever looks after the tenant; in a product the
// link would go to the shop's own staff address. The link is a credential while it lasts, so it's
// printed for the operator and never logged.
//
// It runs in the API image because the API already holds the export link keys, which it needs to
// check links. The worker signs nothing, so it gets no Key Vault access at all.
//
//   Links:BaseUrl   the API's public https address (http://localhost:5080/ in Development)
public static class ExportLinkCommand
{
    public const string Name = "export-link";

    public const string BaseUrlSetting = "Links:BaseUrl";

    private static readonly Uri DevelopmentBaseUrl = new("http://localhost:5080/");

    public static async Task<int> RunAsync(IServiceProvider services, IConfiguration configuration, bool isDevelopment, string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);

        var options = Options(args);
        if (!TenantId.TryParse(options.GetValueOrDefault("--tenant"), out var tenantId)
            || !DateOnly.TryParseExact(options.GetValueOrDefault("--day"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || !TryHours(options.GetValueOrDefault("--hours"), out var lifetime))
        {
            await Console.Error.WriteLineAsync($"usage: {Name} --tenant <tenant ID> --day <yyyy-MM-dd> [--hours <1-24>]");
            return 2;
        }

        var links = services.GetRequiredService<ExportLinkService>();
        if (links.IsEphemeral)
        {
            await Console.Error.WriteLineAsync($"{ExportLinkKeys.Section}:CurrentKeyId and {ExportLinkKeys.Section}:Keys aren't set, so a running API couldn't check the link. Set them in user-secrets.");
            return 2;
        }

        if (await services.GetRequiredService<ITenantDirectory>().FindAsync(tenantId, cancellationToken) is null)
        {
            await Console.Error.WriteLineAsync($"No tenant '{tenantId}'.");
            return 1;
        }

        if (services.GetService<ITenantFileStore>() is not { } files)
        {
            await Console.Error.WriteLineAsync("Exports are written to Blob storage: set Storage:ServiceUri (Storage:ConnectionString locally).");
            return 2;
        }

        var tenant = new TenantContext(tenantId);
        var exports = services.GetRequiredService<IBookingExports>();
        if (await exports.FindByDayAsync(tenant, day, cancellationToken) is not { } export)
        {
            export = await new BookingExportJob(exports, files, services.GetRequiredService<TimeProvider>()).ExportAsync(tenant, day, cancellationToken)
                ?? await exports.FindByDayAsync(tenant, day, cancellationToken)
                ?? throw new InvalidOperationException("The export couldn't be read back.");
        }

        var url = new Uri(BaseUrl(configuration, isDevelopment), $"v1/exports/{links.Create(tenant, export.Id, lifetime)}");
        await output.WriteLineAsync($"{export.FileName}: {export.Rows} booking(s). Valid for {lifetime.TotalHours:N0} hour(s):");
        await output.WriteLineAsync(url.AbsoluteUri);
        return 0;
    }

    private static Uri BaseUrl(IConfiguration configuration, bool isDevelopment)
    {
        if (configuration[BaseUrlSetting] is not { Length: > 0 } value)
        {
            return isDevelopment ? DevelopmentBaseUrl : throw new InvalidOperationException($"{BaseUrlSetting} must be the API's public https address.");
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || !(url.Scheme == Uri.UriSchemeHttps || (isDevelopment && url.Scheme == Uri.UriSchemeHttp))
            || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{BaseUrlSetting} must be an absolute https URL with no query or fragment.");
        }

        return url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
    }

    private static bool TryHours(string? value, out TimeSpan lifetime)
    {
        lifetime = ExportLinkService.DefaultLifetime;
        if (value is null)
        {
            return true;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && hours >= 1 && hours <= ExportLinkService.MaxLifetime.TotalHours)
        {
            lifetime = TimeSpan.FromHours(hours);
            return true;
        }

        return false;
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index + 1 < args.Length; index += 2)
        {
            options[args[index]] = args[index + 1];
        }

        return options;
    }
}
