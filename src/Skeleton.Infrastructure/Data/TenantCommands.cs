using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Skeleton.Infrastructure.Data;

// Raw SQL run as the context's tenant. Statements name the tenant as TenantCommands.Tenant, which
// is the connection's app.tenant_id, written by the tenant interceptor when the connection opens:
// the tenant is never a parameter, so no caller can pass another one.
internal static class TenantCommands
{
    public const string Tenant = $"current_setting('{SkeletonDbContext.TenantSetting}', true)";

    public const string UniqueViolation = "23505";

    public static async Task<DbCommand> CreateAsync(SkeletonDbContext db, string sql, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command;
    }

    public static DbCommand With(this DbCommand command, string name, object? value)
    {
        command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
        return command;
    }
}
