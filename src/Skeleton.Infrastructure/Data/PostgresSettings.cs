using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Skeleton.Infrastructure.Data;

// How a host connects to Postgres. In Azure the connection string names the server, database and
// role, and holds no password: with "Postgres:EntraAuthentication" on, the password is an Entra ID
// token for the host's managed identity, refreshed in the background. Outside Development that's
// the only way in, so no database credential ever sits in app settings.
public sealed class PostgresSettings
{
    public const string Section = "Postgres";
    public const string EntraAuthenticationKey = $"{Section}:EntraAuthentication";

    // Entra ID scope for Azure Database for PostgreSQL.
    public const string EntraScope = "https://ossrdbms-aad.database.windows.net/.default";

    // Tokens last about an hour; refresh well before that, and retry quickly after a failure.
    private static readonly TimeSpan TokenRefresh = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TokenRetry = TimeSpan.FromSeconds(10);

    public PostgresSettings(string connectionString, TokenCredential? entra)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ConnectionString = connectionString;
        Entra = entra;
    }

    public string ConnectionString { get; }

    // The managed identity's credential when signing in with Entra ID; null for a password.
    public TokenCredential? Entra { get; }

    // Null when the connection string isn't configured. Errors name the setting, never its value.
    public static PostgresSettings? From(IConfiguration configuration, string connectionName, bool isDevelopment)
    {
        if (configuration.GetConnectionString(connectionName) is not { Length: > 0 } connectionString)
        {
            return null;
        }

        var entra = configuration.GetValue<bool>(EntraAuthenticationKey);
        var hasPassword = !string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(connectionString).Password);

        if (entra && hasPassword)
        {
            throw new InvalidOperationException($"ConnectionStrings:{connectionName} holds a password, but {EntraAuthenticationKey} is on. Remove the password.");
        }

        if (!entra && !isDevelopment)
        {
            throw new InvalidOperationException(
                $"Outside Development, Postgres is reached with the managed identity: set {EntraAuthenticationKey} to true, and keep passwords out of ConnectionStrings:{connectionName}.");
        }

        return new PostgresSettings(connectionString, entra ? new DefaultAzureCredential() : null);
    }

    // A data source for the configured database, or another one on the same server (the
    // migrator uses "postgres" to create the Entra roles).
    public NpgsqlDataSource CreateDataSource(string? database = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            // Kerberos is never used; without this Npgsql probes for libgssapi, which the
            // container images don't have.
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        if (database is not null)
        {
            connection.Database = database;
        }

        var builder = new NpgsqlDataSourceBuilder(connection.ConnectionString);
        if (Entra is { } credential)
        {
            builder.UsePeriodicPasswordProvider(
                async (_, cancellationToken) => (await credential.GetTokenAsync(new TokenRequestContext([EntraScope]), cancellationToken).ConfigureAwait(false)).Token,
                TokenRefresh,
                TokenRetry);
        }

        return builder.Build();
    }
}
