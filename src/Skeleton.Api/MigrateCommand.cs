using Skeleton.Infrastructure.Data;

namespace Skeleton.Api;

// "Skeleton.Api migrate": brings the schema up to date as the database owner and grants the app
// roles their table access, then exits. In Azure it runs as the migrate Container Apps job under
// the migrator identity, the server's Entra admin, after every deployment.
//
//   ConnectionStrings:SkeletonMigrations   the owner (no password with Entra ID)
//   Postgres:AppRoles                      the roles the API connects as, comma-separated,
//                                          each "name=<Entra object ID>" with Entra ID
public static class MigrateCommand
{
    public const string Name = "migrate";

    public static async Task<int> RunAsync(IConfiguration configuration, bool isDevelopment, CancellationToken cancellationToken)
    {
        var owner = PostgresSettings.From(configuration, SkeletonServices.MigrationsConnection, isDevelopment);
        var roles = DatabaseMigrator.ParseAppRoles(configuration[DatabaseMigrator.AppRolesKey]);

        if (owner is null || roles.Count == 0)
        {
            await Console.Error.WriteLineAsync($"migrate needs ConnectionStrings:{SkeletonServices.MigrationsConnection} (the owner) and {DatabaseMigrator.AppRolesKey} (comma-separated).");
            return 2;
        }

        await DatabaseMigrator.MigrateAsync(owner, roles, cancellationToken);
        Console.WriteLine($"Migrated; table access granted to {roles.Count} app role(s).");
        return 0;
    }
}
