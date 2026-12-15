using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Skeleton.Infrastructure.Data;

// A role an app connects as. With Entra ID, EntraObjectId is the app's managed identity, and the
// role is bound to that object, not to a display name another app registration could copy.
public sealed record AppRole(string Name, Guid? EntraObjectId = null);

// Brings the schema up to date as the database owner, then grants each app role its table access
// (RowLevelSecurity.GrantAppRole), so the roles the apps connect as stay subject to
// row-level security. Development runs it at API startup; in Azure the API image's "migrate" command
// runs it as a Container Apps job under the migrator identity (the server's Entra admin), which
// also creates the Entra roles for the apps' managed identities.
public static class DatabaseMigrator
{
    // "name" or "name=<Entra object ID>", comma-separated.
    public const string AppRolesKey = $"{PostgresSettings.Section}:AppRoles";

    public static Task MigrateAsync(PostgresSettings owner, IReadOnlyList<string> appRoles, CancellationToken cancellationToken) =>
        MigrateAsync(owner, [.. appRoles.Select(name => new AppRole(name))], cancellationToken);

    public static async Task MigrateAsync(PostgresSettings owner, IReadOnlyList<AppRole> appRoles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (appRoles.Count == 0)
        {
            throw new ArgumentException("Name at least one app role to grant table access to.", nameof(appRoles));
        }

        // Validates every name before anything runs.
        var grants = appRoles.Select(role => RowLevelSecurity.GrantAppRole(role.Name)).ToList();

        if (owner.Entra is not null)
        {
            if (appRoles.FirstOrDefault(role => role.EntraObjectId is null) is { } unbound)
            {
                throw new ArgumentException($"With Entra ID every app role needs its identity's object ID ('{unbound.Name}=<object ID>').", nameof(appRoles));
            }

            await EnsureEntraRolesAsync(owner, appRoles, cancellationToken).ConfigureAwait(false);
        }

        await using var dataSource = owner.CreateDataSource();
        await using var context = new SkeletonDbContext(new DbContextOptionsBuilder<SkeletonDbContext>().UseNpgsql(dataSource).Options, tenant: null);
        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

        // Grants run after every migration, so new tables are covered and the app roles can read
        // but not change the migrations history. Raw SQL: a role name can't be a parameter, so
        // GrantAppRole validates it.
        foreach (var grant in grants)
        {
            await context.Database.ExecuteSqlRawAsync(grant, cancellationToken).ConfigureAwait(false);
        }
    }

    // "skeleton_api=<guid>" or "skeleton_app". Names are validated when the
    // migration runs; a malformed object ID is refused here.
    public static IReadOnlyList<AppRole> ParseAppRoles(string? value) =>
    [
        .. (value ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('=', 2, StringSplitOptions.TrimEntries) switch
            {
                [var name] => new AppRole(name),
                [var name, var id] when Guid.TryParse(id, CultureInfo.InvariantCulture, out var objectId) => new AppRole(name, objectId),
                _ => throw new FormatException($"{AppRolesKey}: each entry is a role name, optionally followed by '=<Entra object ID>'."),
            }),
    ];

    // Each app's managed identity signs in as a Postgres role of the same name, bound to the
    // identity's object ID. The roles are created by the Entra admin, from the "postgres"
    // database, as ordinary roles: no superuser, no BYPASSRLS, owning nothing.
    private static async Task EnsureEntraRolesAsync(PostgresSettings owner, IReadOnlyList<AppRole> appRoles, CancellationToken cancellationToken)
    {
        await using var server = owner.CreateDataSource("postgres");
        foreach (var role in appRoles)
        {
            await using var exists = server.CreateCommand("SELECT 1 FROM pg_roles WHERE rolname = $1");
            exists.Parameters.Add(new NpgsqlParameter { Value = role.Name });
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                continue;
            }

            await using var create = server.CreateCommand("SELECT * FROM pgaadauth_create_principal_with_oid($1, $2, 'service', false, false)");
            create.Parameters.Add(new NpgsqlParameter { Value = role.Name });
            create.Parameters.Add(new NpgsqlParameter { Value = role.EntraObjectId!.Value.ToString("D", CultureInfo.InvariantCulture) });
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
