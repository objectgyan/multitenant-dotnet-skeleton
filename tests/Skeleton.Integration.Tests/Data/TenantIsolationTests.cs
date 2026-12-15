using Microsoft.EntityFrameworkCore;
using Npgsql;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Tenancy;

namespace Skeleton.Integration.Tests.Data;

// The database checkpoints, against a real Postgres: the EF Core filter and row-level security
// each hold on their own.
[Collection(TenantDatabaseCollection.Name)]
public sealed class TenantIsolationTests(TenantDatabaseFixture db)
{
    private static readonly TenantContext Northside = TenantDatabaseFixture.Northside;
    private static readonly TenantContext Harbour = TenantDatabaseFixture.Harbour;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Row-level security

    [Fact]
    public async Task The_app_role_cant_bypass_row_level_security()
    {
        var (superuser, bypass) = await db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand("SELECT rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            await reader.ReadAsync(Ct);
            return (reader.GetBoolean(0), reader.GetBoolean(1));
        });

        superuser.ShouldBeFalse();
        bypass.ShouldBeFalse();
    }

    [Fact]
    public async Task The_startup_check_accepts_the_app_role_and_refuses_the_owner()
    {
        await db.Factory.EnsureRowLevelSecurityAppliesAsync(Ct);

        await using var owner = new SkeletonDbContextFactory(db.OwnerConnection);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => owner.EnsureRowLevelSecurityAppliesAsync(Ct));
        error.Message.ShouldContain("row-level security");
    }

    [Fact]
    public async Task The_startup_check_refuses_a_role_that_owns_tables()
    {
        // Not a superuser and no BYPASSRLS, but an owner can turn row-level security off.
        await db.ExecuteAsOwnerAsync("""
            CREATE ROLE table_owner LOGIN PASSWORD 'test-only' NOSUPERUSER NOBYPASSRLS;
            GRANT CREATE ON SCHEMA public TO table_owner;
            SET ROLE table_owner;
            CREATE TABLE owned_by_table_owner (id int);
            RESET ROLE;
            """);
        var connection = new NpgsqlConnectionStringBuilder(db.OwnerConnection) { Username = "table_owner", Password = "test-only" }.ConnectionString;

        await using var factory = new SkeletonDbContextFactory(connection);
        await Should.ThrowAsync<InvalidOperationException>(() => factory.EnsureRowLevelSecurityAppliesAsync(Ct));
    }

    [Fact]
    public void Multiplexing_is_refused_because_the_tenant_setting_is_per_connection() =>
        Should.Throw<ArgumentException>(() => new SkeletonDbContextFactory(db.AppConnection + ";Multiplexing=true"));

    [Fact]
    public async Task The_app_role_can_read_but_not_change_the_migrations_history()
    {
        (await db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand("""SELECT count(*) FROM "__EFMigrationsHistory" """, connection);
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        })).ShouldBeGreaterThan(0);

        var error = await Should.ThrowAsync<PostgresException>(() => db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand("""DELETE FROM "__EFMigrationsHistory" """, connection);
            return await command.ExecuteNonQueryAsync(Ct);
        }));
        error.SqlState.ShouldBe("42501");
    }

    [Theory]
    [InlineData("skeleton_app; DROP TABLE chat_sessions")]
    [InlineData("Skeleton_App")]
    [InlineData("skeleton_app\n")]
    [InlineData("")]
    public void Grants_refuse_a_role_name_that_isnt_a_plain_identifier(string role) =>
        Should.Throw<ArgumentException>(() => RowLevelSecurity.GrantAppRole(role));

    [Fact]
    public async Task Row_level_security_alone_hides_another_tenants_rows()
    {
        var session = await db.Sessions.CreateAsync(Northside, Ct);

        var seen = await db.AsAppAsync(Harbour.TenantId.Value, async connection =>
        {
            await using var command = new NpgsqlCommand("SELECT count(*) FROM chat_sessions WHERE id = @id", connection);
            command.Parameters.AddWithValue("id", session.Id);
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        });

        seen.ShouldBe(0);
    }

    [Fact]
    public async Task Row_level_security_refuses_writing_a_row_for_another_tenant()
    {
        var error = await Should.ThrowAsync<PostgresException>(() => db.AsAppAsync(Northside.TenantId.Value, async connection =>
        {
            await using var command = new NpgsqlCommand("INSERT INTO chat_sessions (id, tenant_id, created_at, turn_count) VALUES (@id, 'shop-harbour', now(), 0)", connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            return await command.ExecuteNonQueryAsync(Ct);
        }));

        error.SqlState.ShouldBe("42501");
    }

    [Fact]
    public async Task Another_tenants_entry_keys_cant_be_changed_or_deleted()
    {
        var deleted = await db.AsAppAsync(Harbour.TenantId.Value, async connection =>
        {
            await using var command = new NpgsqlCommand("DELETE FROM tenant_entry_keys WHERE tenant_id = 'shop-northside'", connection);
            return await command.ExecuteNonQueryAsync(Ct);
        });

        deleted.ShouldBe(0);
        (await db.Directory.FindByWidgetKeyAsync(DevelopmentTenants.Northside.WebChat.PublicKey, Ct)).ShouldNotBeNull();
    }

    // EF Core

    [Fact]
    public async Task The_query_filter_returns_only_the_contexts_tenant()
    {
        var northside = await db.Sessions.CreateAsync(Northside, Ct);
        var harbour = await db.Sessions.CreateAsync(Harbour, Ct);

        await using var context = db.Factory.Create(Northside);
        var ids = await context.Sessions.Where(row => row.Id == northside.Id || row.Id == harbour.Id).Select(row => row.Id).ToListAsync(Ct);

        ids.ShouldBe([northside.Id]);
    }

    [Fact]
    public async Task The_query_filter_holds_on_its_own_even_where_row_level_security_is_bypassed()
    {
        // The superuser owner connection bypasses row-level security, so only the filter is left.
        var northside = await db.Sessions.CreateAsync(Northside, Ct);
        var harbour = await db.Sessions.CreateAsync(Harbour, Ct);
        await using var owner = new SkeletonDbContextFactory(db.OwnerConnection);

        await using var context = owner.Create(Northside);
        var ids = await context.Sessions.Where(row => row.Id == northside.Id || row.Id == harbour.Id).Select(row => row.Id).ToListAsync(Ct);

        ids.ShouldBe([northside.Id]);
    }

    [Fact]
    public async Task Writes_are_stamped_with_the_contexts_tenant()
    {
        var id = Guid.NewGuid();
        await using (var context = db.Factory.Create(Northside))
        {
            context.Sessions.Add(new ChatSessionRow { Id = id, CreatedAt = DateTimeOffset.UtcNow });
            await context.SaveChangesAsync(Ct);
        }

        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_sessions WHERE id = @id AND tenant_id = 'shop-northside'", ("id", id))).ShouldBe(1);
    }

    [Fact]
    public async Task Writing_a_row_for_another_tenant_is_refused_before_it_reaches_the_database()
    {
        await using var context = db.Factory.Create(Northside);
        context.Sessions.Add(new ChatSessionRow { Id = Guid.NewGuid(), TenantId = "shop-harbour", CreatedAt = DateTimeOffset.UtcNow });

        await Should.ThrowAsync<InvalidOperationException>(() => context.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task A_context_without_a_tenant_reads_no_tenant_data_and_writes_none()
    {
        await db.Sessions.CreateAsync(Northside, Ct);
        await using var context = db.Factory.CreateForEntry();

        (await context.Sessions.CountAsync(Ct)).ShouldBe(0);
        (await context.Settings.CountAsync(Ct)).ShouldBe(0);

        context.Sessions.Add(new ChatSessionRow { Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow });
        await Should.ThrowAsync<InvalidOperationException>(() => context.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task A_pooled_connection_never_carries_the_last_tenant_into_the_next_context()
    {
        await db.Sessions.CreateAsync(Northside, Ct);
        await using (var northside = db.Factory.Create(Northside))
        {
            (await northside.Sessions.CountAsync(Ct)).ShouldBeGreaterThan(0);
        }

        for (var i = 0; i < 5; i++)
        {
            await using var entry = db.Factory.CreateForEntry();
            (await entry.Sessions.IgnoreQueryFilters().CountAsync(Ct)).ShouldBe(0); // Test only: proves RLS alone holds on a reused connection.
        }
    }

    // Tenant directory and settings

    [Fact]
    public async Task The_widget_key_resolves_to_its_tenant()
    {
        (await db.Directory.FindByWidgetKeyAsync(DevelopmentTenants.Northside.WebChat.PublicKey, Ct))!.Id.ShouldBe(Northside.TenantId);
        (await db.Directory.FindAsync(Harbour.TenantId, Ct))!.DisplayName.ShouldBe("Harbour Bike Works");
        (await db.Directory.FindByWidgetKeyAsync("pk_test_unknown000000000001", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Each_settings_change_is_a_new_version()
    {
        var settings = TenantDatabaseFixture.NewTenantSettings("ver");
        var tenant = new TenantContext(TenantId.Parse(settings.TenantId));

        (await db.Settings.SaveAsync(tenant, settings, "first", Ct)).ShouldBe(1);
        settings.DisplayName = "Renamed Cycles";
        (await db.Settings.SaveAsync(tenant, settings, "second", Ct)).ShouldBe(2);
        (await db.Settings.SaveIfChangedAsync(tenant, settings, "unchanged", Ct)).ShouldBeNull();

        (await db.Directory.FindAsync(tenant.TenantId, Ct))!.DisplayName.ShouldBe("Renamed Cycles");
        await using var context = db.Factory.Create(tenant);
        (await context.Settings.Select(row => row.ChangedBy).OrderBy(by => by).ToListAsync(Ct)).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task A_tenant_cant_claim_another_tenants_widget_key()
    {
        var settings = TenantDatabaseFixture.NewTenantSettings("thief");
        settings.WebChat.PublicKey = DevelopmentTenants.Northside.WebChat.PublicKey;

        await Should.ThrowAsync<InvalidOperationException>(() =>
            db.Settings.SaveAsync(new TenantContext(TenantId.Parse(settings.TenantId)), settings, "test", Ct));

        (await db.Directory.FindByWidgetKeyAsync(DevelopmentTenants.Northside.WebChat.PublicKey, Ct))!.Id.ShouldBe(Northside.TenantId);
    }

    [Fact]
    public async Task Settings_for_another_tenant_are_refused() =>
        await Should.ThrowAsync<ArgumentException>(() => db.Settings.SaveAsync(Northside, DevelopmentTenants.Harbour, "test", Ct));

    [Fact]
    public async Task Invalid_settings_are_refused_before_anything_is_stored()
    {
        var settings = TenantDatabaseFixture.NewTenantSettings("bad");
        settings.Replies.Remove("priceRefusal");

        await Should.ThrowAsync<ArgumentException>(() =>
            db.Settings.SaveAsync(new TenantContext(TenantId.Parse(settings.TenantId)), settings, "test", Ct));
        (await db.Directory.FindAsync(TenantId.Parse(settings.TenantId), Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Stored_settings_that_name_another_tenant_are_refused_on_load()
    {
        // Written around TenantSettingsStore, as the owner: a row for one tenant holding another's document.
        await db.ExecuteAsOwnerAsync($"""
            INSERT INTO tenant_settings (tenant_id, version, settings, created_at, changed_by)
            VALUES ('shop-test-impostor', 1, '{DevelopmentTenants.Harbour.ToJson().Replace("'", "''", StringComparison.Ordinal)}'::jsonb, now(), 'test');
            """);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            db.Directory.LoadSettingsAsync(new TenantContext(TenantId.Parse("shop-test-impostor")), Ct));
    }

    // Sessions

    [Fact]
    public async Task A_session_is_found_only_by_its_own_tenant()
    {
        var session = await db.Sessions.CreateAsync(Northside, Ct);

        (await db.Sessions.FindAsync(Northside, session.Id, Ct))!.TenantId.ShouldBe(Northside.TenantId);
        (await db.Sessions.FindAsync(Harbour, session.Id, Ct)).ShouldBeNull();
    }
}
