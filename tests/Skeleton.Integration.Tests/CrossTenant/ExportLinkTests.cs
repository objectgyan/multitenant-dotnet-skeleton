using System.Buffers.Text;
using System.Net;
using System.Text;
using Skeleton.Core.Exports;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Security;
using Skeleton.Infrastructure.Storage;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite, export download links (README checkpoint 14), through the real API with
// Azurite. A signed, expiring link is an entry point, and the tenant scope is checked again at
// download time: a validly signed link pairing one shop with another shop's export finds nothing,
// a changed or expired link finds nothing, a tenant removed after the link was made gets nothing,
// and a purged export ends every link to it.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class ExportLinkTests(TenantDatabaseFixture db, AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private static readonly DateOnly Day = new(2034, 4, 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_link_downloads_its_own_shops_export_and_nothing_else()
    {
        using var api = Api();
        var (northside, harbour) = await ExportBothAsync(api);

        using var response = await api.Client.GetAsync(Link(api, TenantDatabaseFixture.Northside, northside.Export.Id), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/csv");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.ShouldBe(northside.Export.FileName);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);

        var csv = await response.Content.ReadAsStringAsync(Ct);
        csv.ShouldContain(northside.Booking.ToString("D"));
        csv.ShouldNotContain(harbour.Booking.ToString("D"));
    }

    [Fact]
    public async Task A_validly_signed_link_pairing_one_shop_with_another_shops_export_finds_nothing()
    {
        using var api = Api();
        var (_, harbour) = await ExportBothAsync(api);

        using var response = await api.Client.GetAsync(Link(api, TenantDatabaseFixture.Northside, harbour.Export.Id), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4007 && entry.Message.Contains("UnknownExport", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_changed_foreign_or_expired_link_finds_nothing_and_every_refusal_looks_the_same()
    {
        using var api = Api();
        var (northside, harbour) = await ExportBothAsync(api);
        var good = new ExportLinkService(TestApi.LinkKeys, api.Clock).Create(TenantDatabaseFixture.Northside, northside.Export.Id, TimeSpan.FromHours(1));
        var parts = good.Split('.');

        // Northside's signature on a payload rewritten to name Harbour and its export.
        var rewritten = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"export|shop-harbour|{harbour.Export.Id:N}|{api.Clock.Now.AddHours(1).ToUnixTimeSeconds()}"));
        var otherKey = new ExportLinkService(new ExportLinkKeys("links-1", new Dictionary<string, byte[]> { ["links-1"] = new byte[32] }), api.Clock)
            .Create(TenantDatabaseFixture.Northside, northside.Export.Id, TimeSpan.FromHours(1));
        var session = await api.StartAsync(TestApi.Northside);

        var tokens = new[]
        {
            $"{parts[0]}.{parts[1]}.{rewritten}.{parts[3]}",
            otherKey,
            $"{parts[0]}.unknown-key.{parts[2]}.{parts[3]}",
            session.Token,
            "not-a-token",
            good[..^2],
        };

        var bodies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            using var response = await api.Client.GetAsync($"/v1/exports/{Uri.EscapeDataString(token)}", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            bodies.Add(TestApi.WithoutTraceId(await response.Content.ReadAsStringAsync(Ct)));
        }

        // Two hours on, the good link has expired too.
        api.Clock.Advance(TimeSpan.FromHours(2));
        using (var expired = await api.Client.GetAsync($"/v1/exports/{good}", Ct))
        {
            expired.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            bodies.Add(TestApi.WithoutTraceId(await expired.Content.ReadAsStringAsync(Ct)));
        }

        bodies.Count.ShouldBe(1);
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4007 && entry.Message.Contains("BadSignature", StringComparison.Ordinal));
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4007 && entry.Message.Contains("Expired", StringComparison.Ordinal));
        api.Logs.Events.ShouldAllBe(entry => !entry.Message.Contains(parts[3], StringComparison.Ordinal), "a link's signature is never logged");
    }

    [Fact]
    public async Task A_tenant_removed_after_the_link_was_made_gets_nothing()
    {
        var settings = TenantDatabaseFixture.NewTenantSettings("gone");
        var gone = new TenantContext(TenantId.Parse(settings.TenantId));
        await db.Settings.SaveIfChangedAsync(gone, settings, "test", Ct);
        using var api = Api();
        var export = (await ExportJob(api).ExportAsync(gone, Day, Ct)) ?? (await new PostgresBookingExports(db.Factory).FindByDayAsync(gone, Day, Ct))!;
        var link = Link(api, gone, export.Id);

        using (var before = await api.Client.GetAsync(link, Ct))
        {
            before.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await db.ExecuteAsOwnerAsync($"DELETE FROM tenant_entry_keys WHERE tenant_id = '{settings.TenantId}'; DELETE FROM tenant_settings WHERE tenant_id = '{settings.TenantId}';");

        using var after = await api.Client.GetAsync(link, Ct);
        after.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        api.Logs.Security.ShouldContain(entry => entry.EventId.Id == 4007 && entry.Message.Contains("UnknownTenant", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_purged_export_ends_every_link_to_it()
    {
        using var api = Api();
        var day = new DateOnly(2034, 4, 2);
        var export = (await ExportJob(api).ExportAsync(TenantDatabaseFixture.Harbour, day, Ct))!;
        var link = Link(api, TenantDatabaseFixture.Harbour, export.Id);

        using (var before = await api.Client.GetAsync(link, Ct))
        {
            before.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await db.ExecuteAsOwnerAsync($"UPDATE booking_exports SET created_at = now() - interval '40 days' WHERE tenant_id = 'shop-harbour' AND day = '{day:yyyy-MM-dd}'");
        await new RetentionJob(new PostgresTenantRetention(db.WorkerFactory), new BlobTenantFileStore(azurite.Blobs), TimeProvider.System).RunAsync(TenantDatabaseFixture.Harbour, Ct);

        using var after = await api.Client.GetAsync(link, Ct);
        after.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public void A_link_lasts_at_most_a_day()
    {
        var links = new ExportLinkService(TestApi.LinkKeys, TimeProvider.System);

        Should.Throw<ArgumentOutOfRangeException>(() => links.Create(TenantDatabaseFixture.Northside, Guid.NewGuid(), TimeSpan.FromHours(25)));
        Should.Throw<ArgumentOutOfRangeException>(() => links.Create(TenantDatabaseFixture.Northside, Guid.NewGuid(), TimeSpan.Zero));
    }

    private TestApi Api() => new(db, new TestApiOptions { StorageConnection = azurite.ConnectionString, Start = new DateTimeOffset(Day.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero) });

    private BookingExportJob ExportJob(TestApi api) => new(new PostgresBookingExports(db.WorkerFactory), new BlobTenantFileStore(azurite.Blobs), api.Clock);

    private static string Link(TestApi api, TenantContext tenant, Guid exportId) =>
        $"/v1/exports/{new ExportLinkService(TestApi.LinkKeys, api.Clock).Create(tenant, exportId, TimeSpan.FromHours(1))}";

    // Each shop books one repair today and exports today, once per test class run. Exports are
    // once per tenant and day, so a later test reuses the first export of the day.
    private async Task<((BookingExport Export, Guid Booking) Northside, (BookingExport Export, Guid Booking) Harbour)> ExportBothAsync(TestApi api)
    {
        var northside = await api.BookAsync(TestApi.Northside);
        var harbour = await api.BookAsync(TestApi.Harbour);
        await db.ExecuteAsOwnerAsync($"DELETE FROM booking_exports WHERE day = '{Day:yyyy-MM-dd}' AND tenant_id IN ('shop-northside', 'shop-harbour')");

        var job = ExportJob(api);
        var northsideExport = (await job.ExportAsync(TenantDatabaseFixture.Northside, Day, Ct))!;
        var harbourExport = (await job.ExportAsync(TenantDatabaseFixture.Harbour, Day, Ct))!;
        return ((northsideExport, northside.SessionId), (harbourExport, harbour.SessionId));
    }
}
