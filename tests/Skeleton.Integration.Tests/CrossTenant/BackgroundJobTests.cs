using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Skeleton.Core.Exports;
using Skeleton.Core.Jobs;
using Skeleton.Core.Tenancy;
using Skeleton.Core.Webhooks;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Storage;
using Skeleton.Worker;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite, background jobs (README checkpoint 12). Jobs run as the worker's own role,
// which row-level security applies to, once per tenant under that tenant's context: an export
// holds only its tenant's bookings and lands in its tenant's container; a queued event that names
// another tenant's booking is rejected, not applied; the purge deletes only the tenant's own rows;
// one tenant's backlog doesn't hold up another's; and the worker won't start as the owner.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class BackgroundJobTests(TenantDatabaseFixture db, AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_shops_export_holds_only_its_own_bookings_in_its_own_container()
    {
        var day = new DateOnly(2034, 2, 1);
        using var api = Api(day);
        var northside = await api.BookAsync(TestApi.Northside, name: "Robin Northfield");
        var harbour = await api.BookAsync(TestApi.Harbour, name: "Sam Harbourview");

        var job = new BookingExportJob(new PostgresBookingExports(db.WorkerFactory), Files(), new TestClock(Noon(day.AddDays(1))));
        var runs = await new TenantJobRunner(new PostgresTenantCatalog(db.WorkerFactory), TimeProvider.System).RunAsync(job, Ct);

        runs.Where(run => run.Tenant.Value is "shop-northside" or "shop-harbour").ShouldAllBe(run => run.Outcome == TenantJobOutcome.Completed && run.Handled == 1);

        var northsideCsv = await ReadAsync(TenantDatabaseFixture.Northside, BookingExport.PathFor(day));
        northsideCsv.ShouldContain(northside.SessionId.ToString("D"));
        northsideCsv.ShouldContain("Robin Northfield");
        northsideCsv.ShouldNotContain(harbour.SessionId.ToString("D"));
        northsideCsv.ShouldNotContain("Sam Harbourview");

        var harbourCsv = await ReadAsync(TenantDatabaseFixture.Harbour, BookingExport.PathFor(day));
        harbourCsv.ShouldContain("Sam Harbourview");
        harbourCsv.ShouldNotContain("Robin Northfield");

        // Run again: each day is exported once.
        (await new TenantJobRunner(new PostgresTenantCatalog(db.WorkerFactory), TimeProvider.System).RunAsync(job, Ct))
            .Where(run => run.Tenant.Value is "shop-northside" or "shop-harbour").ShouldAllBe(run => run.Handled == 0);
    }

    [Fact]
    public async Task An_event_naming_another_shops_booking_is_rejected_and_its_own_is_applied()
    {
        var day = new DateOnly(2034, 2, 2);
        using var api = Api(day);
        var harbourBooking = await api.BookAsync(TestApi.Harbour);
        var northsideBooking = await api.BookAsync(TestApi.Northside);
        var stolen = "evt_" + Guid.NewGuid().ToString("N");
        var own = "evt_" + Guid.NewGuid().ToString("N");

        // Validly signed by Northside's own system, one naming Harbour's booking.
        (await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, TestApi.BookingConfirmed(stolen, harbourBooking.SessionId), TestApi.NorthsideWebhookKey)).Dispose();
        (await api.PostWebhookAsync(TestApi.Northside.WebhookEndpoint, TestApi.BookingConfirmed(own, northsideBooking.SessionId), TestApi.NorthsideWebhookKey)).Dispose();

        var job = new WebhookEventJob(new PostgresWebhookInbox(db.WorkerFactory), new PostgresBookingConfirmations(db.WorkerFactory), TimeProvider.System);
        (await job.RunAsync(TenantDatabaseFixture.Northside, Ct)).ShouldBeGreaterThanOrEqualTo(2);

        (await StatusAsync(stolen)).ShouldBe(nameof(WebhookEventStatus.Rejected));
        (await StatusAsync(own)).ShouldBe(nameof(WebhookEventStatus.Applied));
        (await db.CountAsOwnerAsync("SELECT count(*) FROM booking_confirmations WHERE session_id = @session", ("session", harbourBooking.SessionId))).ShouldBe(0);
        (await db.CountAsOwnerAsync(
            "SELECT count(*) FROM booking_confirmations WHERE session_id = @session AND tenant_id = 'shop-northside' AND drop_off_day = 'wednesday'",
            ("session", northsideBooking.SessionId))).ShouldBe(1);

        // The confirmation reaches the shop's own export.
        var export = await new BookingExportJob(new PostgresBookingExports(db.WorkerFactory), Files(), new TestClock(Noon(day.AddDays(1))))
            .ExportAsync(TenantDatabaseFixture.Northside, day, Ct);
        export!.Rows.ShouldBe(1);
        (await ReadAsync(TenantDatabaseFixture.Northside, export.Path)).ShouldEndWith("\"wednesday\"\r\n");
    }

    [Fact]
    public async Task One_shops_backlog_doesnt_hold_up_another_shops_events()
    {
        var backlog = await NewTenantAsync("backlog");
        var quiet = await NewTenantAsync("quiet");
        await QueueAsync(backlog, 250);
        await QueueAsync(quiet, 1);

        var job = new WebhookEventJob(new PostgresWebhookInbox(db.WorkerFactory), new PostgresBookingConfirmations(db.WorkerFactory), TimeProvider.System);
        var runs = await new TenantJobRunner(new FixedCatalog(backlog.TenantId, quiet.TenantId), TimeProvider.System).RunAsync(job, Ct);

        runs.Single(run => run.Tenant == backlog.TenantId).Handled.ShouldBe(WebhookEventJob.BatchSize);
        runs.Single(run => run.Tenant == quiet.TenantId).Handled.ShouldBe(1);
        (await PendingAsync(backlog)).ShouldBe(250 - WebhookEventJob.BatchSize);
        (await PendingAsync(quiet)).ShouldBe(0);
    }

    [Fact]
    public async Task The_purge_deletes_only_the_shops_own_expired_rows_and_files()
    {
        var day = new DateOnly(2034, 2, 3);
        var exports = new PostgresBookingExports(db.WorkerFactory);
        var clock = new TestClock(Noon(day.AddDays(1)));
        var job = new BookingExportJob(exports, Files(), clock);
        var northsideExport = (await job.ExportAsync(TenantDatabaseFixture.Northside, day, Ct))!;
        var harbourExport = (await job.ExportAsync(TenantDatabaseFixture.Harbour, day, Ct))!;
        var key = "purge-" + Guid.NewGuid().ToString("N");
        await db.ExecuteAsOwnerAsync($"""
            UPDATE booking_exports SET created_at = now() - interval '40 days' WHERE day = '{day:yyyy-MM-dd}';
            INSERT INTO idempotency_keys (tenant_id, key, fingerprint, created_at) VALUES
                ('shop-northside', '{key}', '\x00', now() - interval '2 days'),
                ('shop-harbour', '{key}', '\x00', now() - interval '2 days');
            """);

        await new RetentionJob(new PostgresTenantRetention(db.WorkerFactory), Files(), TimeProvider.System).RunAsync(TenantDatabaseFixture.Northside, Ct);

        (await db.CountAsOwnerAsync("SELECT count(*) FROM idempotency_keys WHERE key = @key AND tenant_id = 'shop-northside'", ("key", key))).ShouldBe(0);
        (await db.CountAsOwnerAsync("SELECT count(*) FROM idempotency_keys WHERE key = @key AND tenant_id = 'shop-harbour'", ("key", key))).ShouldBe(1);
        (await exports.FindAsync(TenantDatabaseFixture.Northside, northsideExport.Id, Ct)).ShouldBeNull();
        (await exports.FindAsync(TenantDatabaseFixture.Harbour, harbourExport.Id, Ct)).ShouldNotBeNull();
        (await Files().OpenReadAsync(TenantDatabaseFixture.Northside, northsideExport.Path, Ct)).ShouldBeNull();
        (await ReadAsync(TenantDatabaseFixture.Harbour, harbourExport.Path)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task The_worker_role_is_one_row_level_security_applies_to()
    {
        await db.WorkerFactory.EnsureRowLevelSecurityAppliesAsync(Ct);

        // As the worker role with no tenant set, raw SQL and all, every tenant table is empty.
        await db.Sessions.CreateAsync(TenantDatabaseFixture.Northside, Ct);
        await db.ExecuteAsOwnerAsync($"""
            INSERT INTO webhook_events (tenant_id, id, event_id, booking_id, drop_off_day, status, received_at)
            VALUES ('shop-northside', gen_random_uuid(), 'evt_{Guid.NewGuid():N}', gen_random_uuid(), 'monday', 'Rejected', now());
            INSERT INTO idempotency_keys (tenant_id, key, fingerprint, created_at) VALUES ('shop-northside', 'role-{Guid.NewGuid():N}', '\x00', now());
            INSERT INTO booking_exports (tenant_id, id, day, path, rows, created_at) VALUES ('shop-northside', gen_random_uuid(), '2034-03-01', 'exports/x.csv', 0, now());
            """);
        await using var connection = new Npgsql.NpgsqlConnection(db.WorkerConnection);
        await connection.OpenAsync(Ct);
        foreach (var table in new[] { "webhook_events", "booking_exports", "idempotency_keys", "chat_sessions" })
        {
            await using var command = new Npgsql.NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
            ((long)(await command.ExecuteScalarAsync(Ct))!).ShouldBe(0, $"the worker role read {table} with no tenant set");
        }
    }

    [Fact]
    public async Task The_worker_wont_start_on_the_owners_connection()
    {
        var (services, configuration, environment) = Worker(Environments.Development, ("ConnectionStrings:Skeleton", db.OwnerConnection));
        await using var provider = services.BuildServiceProvider();

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => provider.PrepareAsync(configuration, environment, Ct));
        refused.Message.ShouldContain("row-level security wouldn't apply");
    }

    [Fact]
    public void Outside_development_the_worker_refuses_to_hold_the_owners_connection_at_all()
    {
        var refused = Should.Throw<InvalidOperationException>(() => Worker(
            Environments.Production,
            ("ConnectionStrings:Skeleton", "Host=db.example.com;Database=skeleton;Username=skel_worker"),
            ("Postgres:EntraAuthentication", "true"),
            ("ConnectionStrings:SkeletonMigrations", "Host=db.example.com;Database=skeleton;Username=skel_migrator")));

        refused.Message.ShouldContain("never holds the owner's connection");
    }

    private (IServiceCollection Services, IConfiguration Configuration, IHostEnvironment Environment) Worker(string environmentName, params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Storage:ConnectionString", azurite.ConnectionString), .. settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value))])
            .Build();
        var environment = new HostingEnvironment { EnvironmentName = environmentName, ApplicationName = "Skeleton.Worker", ContentRootPath = AppContext.BaseDirectory };
        var services = new ServiceCollection().AddLogging();
        services.AddSkeletonWorker(configuration, environment);
        return (services, configuration, environment);
    }

    private TestApi Api(DateOnly day) => new(db, new TestApiOptions { Start = Noon(day).AddHours(-2) });

    private BlobTenantFileStore Files() => new(azurite.Blobs);

    private async Task<string> ReadAsync(TenantContext tenant, string path)
    {
        await using var stream = await Files().OpenReadAsync(tenant, path, Ct);
        stream.ShouldNotBeNull($"{path} isn't in {tenant.TenantId}'s container");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(Ct);
    }

    private async Task<TenantContext> NewTenantAsync(string suffix)
    {
        var settings = TenantDatabaseFixture.NewTenantSettings(suffix);
        var tenant = new TenantContext(TenantId.Parse(settings.TenantId));
        await db.Settings.SaveIfChangedAsync(tenant, settings, "test", Ct);
        await db.ExecuteAsOwnerAsync($"DELETE FROM webhook_events WHERE tenant_id = '{settings.TenantId}'");
        return tenant;
    }

    private Task QueueAsync(TenantContext tenant, int count) => db.ExecuteAsOwnerAsync($"""
        INSERT INTO webhook_events (tenant_id, id, event_id, booking_id, drop_off_day, status, received_at)
        SELECT '{tenant.TenantId}', gen_random_uuid(), 'evt_queued' || n, gen_random_uuid(), 'monday', 'Pending', now() - interval '1 minute' + n * interval '1 millisecond'
        FROM generate_series(1, {count}) AS n;
        """);

    private Task<long> PendingAsync(TenantContext tenant) =>
        db.CountAsOwnerAsync("SELECT count(*) FROM webhook_events WHERE tenant_id = @tenant AND status = 'Pending'", ("tenant", tenant.TenantId.Value));

    private async Task<string> StatusAsync(string eventId) =>
        await db.AsAppAsync(TestApi.Northside.TenantId, async connection =>
        {
            await using var command = new Npgsql.NpgsqlCommand("SELECT status FROM webhook_events WHERE event_id = @event", connection);
            command.Parameters.AddWithValue("event", eventId);
            return (string)(await command.ExecuteScalarAsync(Ct))!;
        });

    private static DateTimeOffset Noon(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    private sealed class FixedCatalog(params TenantId[] tenants) : ITenantCatalog
    {
        public Task<IReadOnlyList<TenantId>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TenantId>>(tenants);
    }
}
