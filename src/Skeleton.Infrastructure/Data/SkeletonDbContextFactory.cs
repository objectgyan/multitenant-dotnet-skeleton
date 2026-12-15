using System.Data.Common;
using System.Text.RegularExpressions;
using Skeleton.Core.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Skeleton.Infrastructure.Data;

// Creates SkeletonDbContexts over one shared connection pool. Code that touches tenant data asks
// for a context for a TenantContext; only entry resolution asks for one without.
public sealed class SkeletonDbContextFactory : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly DbContextOptions<SkeletonDbContext> _options;

    public SkeletonDbContextFactory(string connectionString)
        : this(new PostgresSettings(connectionString, entra: null))
    {
    }

    // With Entra ID, each new physical connection signs in with a fresh managed identity token.
    public SkeletonDbContextFactory(PostgresSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Multiplexing runs commands on whichever connection is free, not the one the tenant
        // setting was written to, so row-level security could see another request's tenant.
        if (new NpgsqlConnectionStringBuilder(settings.ConnectionString).Multiplexing)
        {
            throw new ArgumentException("Multiplexing can't be used: the tenant setting is per connection.", nameof(settings));
        }

        _dataSource = settings.CreateDataSource();
        _options = new DbContextOptionsBuilder<SkeletonDbContext>()
            .UseNpgsql(_dataSource)
            .AddInterceptors(TenantConnectionInterceptor.Instance)
            .Options;
    }

    public SkeletonDbContext Create(TenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return new SkeletonDbContext(_options, tenant);
    }

    // For the entry lookups only: tenant-owned tables return nothing and refuse writes.
    public SkeletonDbContext CreateForEntry() => new(_options, null);

    // Fails startup if the app's role would escape row-level security: a superuser or BYPASSRLS
    // role skips every policy, and a table owner can turn them off.
    public async Task EnsureRowLevelSecurityAppliesAsync(CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand("""
            SELECT r.rolname, r.rolsuper, r.rolbypassrls,
                   EXISTS (SELECT 1 FROM pg_tables t WHERE t.schemaname = 'public' AND t.tableowner = current_user)
            FROM pg_roles r WHERE r.rolname = current_user
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        if (reader.GetBoolean(1) || reader.GetBoolean(2) || reader.GetBoolean(3))
        {
            throw new InvalidOperationException(
                $"The database role '{reader.GetString(0)}' is a superuser, has BYPASSRLS or owns tables, so row-level security wouldn't apply. Connect as the app role (NOSUPERUSER NOBYPASSRLS, granted by RowLevelSecurity.GrantAppRole).");
        }
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}

// Writes the context's tenant to the connection's app.tenant_id setting every time a connection
// is opened, including reused pooled ones, so the row-level security policies always see the
// right tenant, or "" (nothing) when there's none.
internal sealed class TenantConnectionInterceptor : DbConnectionInterceptor
{
    public static readonly TenantConnectionInterceptor Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = Command(connection, eventData);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await using var command = Command(connection, eventData);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DbCommand Command(DbConnection connection, ConnectionEndEventData eventData)
    {
        var tenant = (eventData.Context as SkeletonDbContext)?.TenantKey ?? "";
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT set_config('{SkeletonDbContext.TenantSetting}', @tenant, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "tenant";
        parameter.Value = tenant;
        command.Parameters.Add(parameter);
        return command;
    }
}

// For `dotnet ef migrations`: a context with no tenant and no live database.
public sealed class DesignTimeSkeletonDbContextFactory : IDesignTimeDbContextFactory<SkeletonDbContext>
{
    public SkeletonDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SkeletonDbContext>().UseNpgsql("Host=localhost;Database=skeleton").Options, null);
}

// The row-level security SQL that migrations apply to tenant tables. Every policy compares the
// row's tenant_id with app.tenant_id; with the setting missing or empty nothing matches. FORCE
// makes the table owner subject to it too. Superusers always bypass RLS, so the app must
// connect as a role without SUPERUSER or BYPASSRLS (see GrantAppRole).
public static partial class RowLevelSecurity
{
    private const string Tenant = $"current_setting('{SkeletonDbContext.TenantSetting}', true)";

    public static string TenantIsolation(string table) => $"""
        ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_isolation ON {table}
            USING (tenant_id = {Tenant})
            WITH CHECK (tenant_id = {Tenant});
        """;

    // Anyone may read the entry lookup; only the tenant itself may write its own keys.
    public static string EntryLookup(string table) => $"""
        ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
        CREATE POLICY entry_lookup ON {table} FOR SELECT USING (true);
        CREATE POLICY entry_insert ON {table} FOR INSERT WITH CHECK (tenant_id = {Tenant});
        CREATE POLICY entry_update ON {table} FOR UPDATE USING (tenant_id = {Tenant}) WITH CHECK (tenant_id = {Tenant});
        CREATE POLICY entry_delete ON {table} FOR DELETE USING (tenant_id = {Tenant});
        """;

    // Gives the application role read and write access to the tables, read-only access to the
    // migrations history, and nothing that bypasses RLS. Run by the database owner after every
    // migration (Development startup does it locally).
    public static string GrantAppRole(string role)
    {
        if (!RoleName().IsMatch(role))
        {
            throw new ArgumentException("A role name is lowercase letters, digits and underscores.", nameof(role));
        }

        return $"""
            GRANT USAGE ON SCHEMA public TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role};
            GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO {role};
            REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON "__EFMigrationsHistory" FROM {role};
            """;
    }

    // \z, not $: $ also matches before a trailing newline.
    [GeneratedRegex(@"\A[a-z_][a-z0-9_]{0,62}\z")]
    private static partial Regex RoleName();
}
