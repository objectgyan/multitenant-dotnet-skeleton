using Npgsql;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Tenancy;
using Testcontainers.PostgreSql;

namespace Skeleton.Integration.Tests;

// A real Postgres 16 set up the way production is: migrations run as the owner, the API connects
// as skeleton_app and the worker as skeleton_worker, roles that can't bypass row-level security.
// The two fictional shops are seeded through the settings store.
public sealed class TenantDatabaseFixture : IAsyncLifetime
{
    public const string Image = "postgres:16-alpine";
    public const string AppRole = "skeleton_app";
    public const string WorkerRole = "skeleton_worker";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();

    public string OwnerConnection => _container.GetConnectionString();

    public string AppConnection { get; private set; } = "";

    public SkeletonDbContextFactory Factory { get; private set; } = null!;

    public string WorkerConnection { get; private set; } = "";

    // As the worker connects: its own role, no wider than the API's.
    public SkeletonDbContextFactory WorkerFactory { get; private set; } = null!;

    public TenantSettingsStore Settings { get; private set; } = null!;

    public PostgresTenantDirectory Directory { get; private set; } = null!;

    public PostgresChatSessionRegistry Sessions { get; private set; } = null!;

    public PostgresConversationStore Conversations { get; private set; } = null!;

    public static TenantContext Northside { get; } = new(TenantId.Parse("shop-northside"));

    public static TenantContext Harbour { get; } = new(TenantId.Parse("shop-harbour"));

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        // As in Azure: the app role exists first, then the migrator migrates as the owner and
        // grants the role its table access.
        await ExecuteAsOwnerAsync($"CREATE ROLE {AppRole} LOGIN PASSWORD 'test-only' NOSUPERUSER NOBYPASSRLS;");
        await ExecuteAsOwnerAsync($"CREATE ROLE {WorkerRole} LOGIN PASSWORD 'test-only' NOSUPERUSER NOBYPASSRLS;");
        await DatabaseMigrator.MigrateAsync(new PostgresSettings(OwnerConnection, entra: null), [AppRole, WorkerRole], CancellationToken.None);

        AppConnection = new NpgsqlConnectionStringBuilder(OwnerConnection) { Username = AppRole, Password = "test-only" }.ConnectionString;
        WorkerConnection = new NpgsqlConnectionStringBuilder(OwnerConnection) { Username = WorkerRole, Password = "test-only" }.ConnectionString;
        Factory = new SkeletonDbContextFactory(AppConnection);
        WorkerFactory = new SkeletonDbContextFactory(WorkerConnection);
        Settings = new TenantSettingsStore(Factory, TimeProvider.System);
        Directory = new PostgresTenantDirectory(Factory);
        Sessions = new PostgresChatSessionRegistry(Factory, TimeProvider.System);
        Conversations = new PostgresConversationStore(Factory, TimeProvider.System);

        foreach (var settings in DevelopmentTenants.All)
        {
            await Settings.SaveAsync(new TenantContext(TenantId.Parse(settings.TenantId)), settings, "test seed", CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await WorkerFactory.DisposeAsync();
        await _container.DisposeAsync();
    }

    public async Task ExecuteAsOwnerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(OwnerConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // What's really stored, read as the database owner (no filter, no row-level security).
    public async Task<long> CountAsOwnerAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(OwnerConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (long)(await command.ExecuteScalarAsync())!;
    }

    // Raw SQL as the app role with the given tenant setting (null: never set), bypassing EF Core,
    // so tests see what row-level security alone allows.
    public async Task<T> AsAppAsync<T>(string? tenant, Func<NpgsqlConnection, Task<T>> work)
    {
        await using var connection = new NpgsqlConnection(AppConnection);
        await connection.OpenAsync();
        if (tenant is not null)
        {
            await using var set = new NpgsqlCommand($"SELECT set_config('{SkeletonDbContext.TenantSetting}', @tenant, false)", connection);
            set.Parameters.AddWithValue("tenant", tenant);
            await set.ExecuteNonQueryAsync();
        }

        return await work(connection);
    }

    // A fresh, valid tenant for tests that change settings, so the seeded shops stay as they are.
    public static TenantSettingsDocument NewTenantSettings(string suffix)
    {
        var settings = TenantSettingsDocument.Parse(DevelopmentTenants.Northside.ToJson());
        settings.TenantId = $"shop-test-{suffix}";
        settings.DisplayName = $"Test {suffix} Cycles";
        settings.WebChat.PublicKey = $"pk_test_test{suffix}000000000001";
        settings.WebChat.AllowedOrigins = [$"https://www.test{suffix}.example.com"];
        settings.Webhooks = new TenantSettingsDocument.WebhookSettings { EndpointId = $"wh_test_test{suffix}000000000001" };
        return settings;
    }
}

[CollectionDefinition(Name)]
public sealed class TenantDatabaseCollection : ICollectionFixture<TenantDatabaseFixture>
{
    public const string Name = "TenantDatabase";
}
