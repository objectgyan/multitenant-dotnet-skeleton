using Npgsql;

namespace Skeleton.Integration.Tests.CrossTenant;

// Cross-tenant suite, keys (README checkpoint 15). Row-level security hides another tenant's rows,
// but a unique index still spans every tenant: on a value a client picks, the second tenant's
// insert collides with the first's, and the error says the value is taken. So every unique index
// on a tenant table leads with tenant_id. And Postgres checks foreign keys without row-level
// security, so every foreign key between tenant tables includes tenant_id, or a row for one
// tenant could point at another tenant's row.
//
// Read from the database's own catalog, not the EF model, so an index or key added by hand in a
// migration is checked too. The few exceptions are listed here, each with its reason.
[Collection(TenantDatabaseCollection.Name)]
[Trait("Category", TestApi.CrossTenant)]
public sealed class UniqueKeyTests(TenantDatabaseFixture db)
{
    // Unique indexes on tenant tables that may lead with something else. Nothing a client sends
    // can choose these values, so they can't collide by a client's choice.
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["PK_chat_sessions"] = "id is a server-generated GUID (PostgresChatSessionRegistry); clients never pick it",
        ["PK_chat_turns"] = "under a server-generated session ID; the sequence comes from code",
        ["PK_tenant_entry_keys"] = "the entry lookup: global by design, one widget key or webhook endpoint per tenant, issued by the platform",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_unique_index_on_a_tenant_table_leads_with_tenant_id()
    {
        var indexes = await UniqueIndexesAsync();
        indexes.Count.ShouldBeGreaterThan(Exempt.Count, "the catalog query found too few indexes to mean anything");

        var breaches = indexes
            .Where(index => index.FirstColumn != "tenant_id" && !Exempt.ContainsKey(index.Name))
            .Select(index => $"{index.Table}.{index.Name} leads with {index.FirstColumn}")
            .ToList();

        breaches.ShouldBeEmpty("Lead with tenant_id, or add the index to Exempt with the reason a client can never choose its values.");
    }

    [Fact]
    public async Task Every_exemption_still_exists()
    {
        var names = (await UniqueIndexesAsync()).Select(index => index.Name).ToHashSet(StringComparer.Ordinal);

        Exempt.Keys.Where(name => !names.Contains(name)).ShouldBeEmpty("Remove exemptions for indexes that are gone.");
    }

    [Fact]
    public async Task Every_foreign_key_between_tenant_tables_includes_tenant_id()
    {
        var keys = await db.AsAppAsync(null, async connection =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT con.conname,
                       EXISTS (SELECT 1 FROM unnest(con.conkey, con.confkey) AS k(child, parent)
                               JOIN pg_attribute ca ON ca.attrelid = con.conrelid AND ca.attnum = k.child
                               JOIN pg_attribute pa ON pa.attrelid = con.confrelid AND pa.attnum = k.parent
                               WHERE ca.attname = 'tenant_id' AND pa.attname = 'tenant_id')
                FROM pg_constraint con
                WHERE con.contype = 'f' AND con.connamespace = 'public'::regnamespace
                  AND {HasTenantColumn("con.conrelid")} AND {HasTenantColumn("con.confrelid")}
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var found = new List<(string Name, bool Includes)>();
            while (await reader.ReadAsync(Ct))
            {
                found.Add((reader.GetString(0), reader.GetBoolean(1)));
            }

            return found;
        });

        keys.ShouldNotBeEmpty();
        keys.Where(key => !key.Includes).Select(key => key.Name).ShouldBeEmpty("A foreign key between tenant tables must pair tenant_id with tenant_id.");
    }

    // What the rule above holds the database to: as Northside, with RLS in force, a turn that
    // points at Harbour's session is refused by the foreign key itself.
    [Fact]
    public async Task A_row_for_one_tenant_cant_point_at_another_tenants_session()
    {
        var harbourSession = await db.Sessions.CreateAsync(TenantDatabaseFixture.Harbour, Ct);

        var error = await Should.ThrowAsync<PostgresException>(() => db.AsAppAsync(TestApi.Northside.TenantId, async connection =>
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO chat_turns (session_id, sequence, tenant_id, speaker, text, at) VALUES (@session, 0, 'shop-northside', 'Customer', 'x', now())",
                connection);
            command.Parameters.AddWithValue("session", harbourSession.Id);
            return await command.ExecuteNonQueryAsync(Ct);
        }));

        error.SqlState.ShouldBe(PostgresErrorCodes.ForeignKeyViolation);
    }

    // Why the rule exists, shown on a scratch table outside the app's schema: with row-level
    // security on and a unique index on the key alone, Harbour can't read Northside's row, but its
    // insert of the same key fails, which tells Harbour the key is in use. On (tenant_id, key) it
    // succeeds and nothing is learned.
    [Fact]
    public async Task A_unique_index_on_the_key_alone_tells_one_tenant_another_used_it()
    {
        await db.ExecuteAsOwnerAsync($"""
            DROP SCHEMA IF EXISTS leak_demo CASCADE;
            CREATE SCHEMA leak_demo;
            CREATE TABLE leak_demo.key_only (tenant_id text NOT NULL, key text NOT NULL, UNIQUE (key));
            CREATE TABLE leak_demo.tenant_and_key (tenant_id text NOT NULL, key text NOT NULL, UNIQUE (tenant_id, key));
            ALTER TABLE leak_demo.key_only ENABLE ROW LEVEL SECURITY;
            ALTER TABLE leak_demo.key_only FORCE ROW LEVEL SECURITY;
            ALTER TABLE leak_demo.tenant_and_key ENABLE ROW LEVEL SECURITY;
            ALTER TABLE leak_demo.tenant_and_key FORCE ROW LEVEL SECURITY;
            CREATE POLICY t ON leak_demo.key_only USING (tenant_id = current_setting('app.tenant_id', true)) WITH CHECK (tenant_id = current_setting('app.tenant_id', true));
            CREATE POLICY t ON leak_demo.tenant_and_key USING (tenant_id = current_setting('app.tenant_id', true)) WITH CHECK (tenant_id = current_setting('app.tenant_id', true));
            GRANT USAGE ON SCHEMA leak_demo TO {TenantDatabaseFixture.AppRole};
            GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA leak_demo TO {TenantDatabaseFixture.AppRole};
            """);

        try
        {
            foreach (var table in new[] { "key_only", "tenant_and_key" })
            {
                await InsertAsync(TestApi.Northside.TenantId, table);
            }

            // Harbour sees none of Northside's rows in either table...
            (await CountAsync(TestApi.Harbour.TenantId, "key_only")).ShouldBe(0);

            // ...but on the key alone its own insert collides with Northside's.
            var leak = await Should.ThrowAsync<PostgresException>(() => InsertAsync(TestApi.Harbour.TenantId, "key_only"));
            leak.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);

            await InsertAsync(TestApi.Harbour.TenantId, "tenant_and_key");
            (await CountAsync(TestApi.Harbour.TenantId, "tenant_and_key")).ShouldBe(1);
        }
        finally
        {
            await db.ExecuteAsOwnerAsync("DROP SCHEMA leak_demo CASCADE;");
        }
    }

    private Task<int> InsertAsync(string tenant, string table) => db.AsAppAsync(tenant, async connection =>
    {
        await using var command = new NpgsqlCommand($"INSERT INTO leak_demo.{table} (tenant_id, key) VALUES (@tenant, 'order-0001')", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        return await command.ExecuteNonQueryAsync(Ct);
    });

    private Task<long> CountAsync(string tenant, string table) => db.AsAppAsync(tenant, async connection =>
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM leak_demo.{table}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    });

    private Task<List<(string Table, string Name, string FirstColumn)>> UniqueIndexesAsync() => db.AsAppAsync(null, async connection =>
    {
        await using var command = new NpgsqlCommand($"""
            SELECT t.relname, i.relname, a.attname
            FROM pg_index x
            JOIN pg_class i ON i.oid = x.indexrelid
            JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = x.indkey[0]
            WHERE x.indisunique AND t.relnamespace = 'public'::regnamespace AND {HasTenantColumn("t.oid")}
            ORDER BY t.relname, i.relname
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var found = new List<(string, string, string)>();
        while (await reader.ReadAsync(Ct))
        {
            found.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return found;
    });

    private static string HasTenantColumn(string relation) =>
        $"EXISTS (SELECT 1 FROM pg_attribute c WHERE c.attrelid = {relation} AND c.attname = 'tenant_id' AND NOT c.attisdropped)";
}
