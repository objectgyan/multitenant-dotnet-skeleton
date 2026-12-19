using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// A row written for one tenant: its TenantId is stamped from the TenantContext on insert, and a
// write for another tenant is refused.
public interface ITenantStamped
{
    string TenantId { get; set; }
}

// A row that belongs to one tenant: also filtered on read by EF Core and protected by a Postgres
// row-level security policy (README, "Fifteen isolation checkpoints").
public interface ITenantOwned : ITenantStamped;

public sealed class TenantSettingsRow : ITenantOwned
{
    public string TenantId { get; set; } = "";

    public int Version { get; set; }

    // The settings document as JSON (TenantSettingsDocument).
    public string Settings { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public string ChangedBy { get; set; } = "";
}

public sealed class ChatSessionRow : ITenantOwned
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    // BookingStateJson; null until the transcript starts.
    public string? State { get; set; }

    // Lines stored so far. A turn is saved only if this is still what it read (optimistic concurrency).
    public int TurnCount { get; set; }
}

// One line of a chat transcript.
public sealed class ChatTurnRow : ITenantOwned
{
    public Guid SessionId { get; set; }

    public int Sequence { get; set; }

    public string TenantId { get; set; } = "";

    public string Speaker { get; set; } = "";

    public string Text { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

// The entry lookup (tenant_entry_keys): widget key or webhook endpoint ID to tenant. The only
// tenant data read before a TenantContext exists, so it isn't filtered on read; writes are still
// stamped and checked by row-level security.
public sealed class TenantEntryKeyRow : ITenantStamped
{
    public const string WidgetKey = "widget";

    public const string WebhookEndpoint = "webhook";

    public string Kind { get; set; } = "";

    public string Value { get; set; } = "";

    public string TenantId { get; set; } = "";
}

// The database, seen as one tenant. Create it through SkeletonDbContextFactory: with a
// TenantContext every tenant-owned query is filtered to that tenant, every write is stamped
// with it, and the connection carries it for row-level security. Without one (entry lookups),
// tenant-owned tables return nothing and refuse writes.
public sealed class SkeletonDbContext : DbContext
{
    // The Postgres setting the row-level security policies read.
    public const string TenantSetting = "app.tenant_id";

    // "" when there's no tenant: no row has an empty tenant ID, so filters and policies match nothing.
    private readonly string _tenantId;

    public SkeletonDbContext(DbContextOptions<SkeletonDbContext> options, TenantContext? tenant)
        : base(options)
    {
        Tenant = tenant;
        _tenantId = tenant?.TenantId.Value ?? "";
    }

    public TenantContext? Tenant { get; }

    internal string TenantKey => _tenantId;

    public DbSet<TenantSettingsRow> Settings => Set<TenantSettingsRow>();

    public DbSet<TenantEntryKeyRow> EntryKeys => Set<TenantEntryKeyRow>();

    public DbSet<ChatSessionRow> Sessions => Set<ChatSessionRow>();

    public DbSet<ChatTurnRow> Turns => Set<ChatTurnRow>();

    public DbSet<TokenWindowRow> TokenWindows => Set<TokenWindowRow>();

    public DbSet<WebhookEventRow> WebhookEvents => Set<WebhookEventRow>();

    public DbSet<BookingConfirmationRow> Confirmations => Set<BookingConfirmationRow>();

    public DbSet<BookingExportRow> Exports => Set<BookingExportRow>();

    public DbSet<IdempotencyKeyRow> IdempotencyKeys => Set<IdempotencyKeyRow>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTenant();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTenant();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantSettingsRow>(entity =>
        {
            entity.ToTable("tenant_settings");
            entity.HasKey(row => new { row.TenantId, row.Version });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.Version).HasColumnName("version");
            entity.Property(row => row.Settings).HasColumnName("settings").HasColumnType("jsonb");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.ChangedBy).HasColumnName("changed_by").HasMaxLength(200);
        });

        modelBuilder.Entity<TenantEntryKeyRow>(entity =>
        {
            entity.ToTable("tenant_entry_keys");
            entity.HasKey(row => new { row.Kind, row.Value });
            entity.Property(row => row.Kind).HasColumnName("kind").HasMaxLength(16);
            entity.Property(row => row.Value).HasColumnName("value").HasMaxLength(254);
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.HasIndex(row => row.TenantId);
        });

        modelBuilder.Entity<ChatSessionRow>(entity =>
        {
            entity.ToTable("chat_sessions");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.State).HasColumnName("state").HasColumnType("jsonb");
            entity.Property(row => row.TurnCount).HasColumnName("turn_count").IsConcurrencyToken();
            entity.HasIndex(row => new { row.TenantId, row.CreatedAt });

            // What rows in other tables point at. Postgres checks foreign keys without row-level
            // security, so a key on the session ID alone would let a row for one tenant point at
            // another tenant's session; on (tenant_id, id) it can't.
            entity.HasAlternateKey(row => new { row.TenantId, row.Id });
        });

        modelBuilder.Entity<ChatTurnRow>(entity =>
        {
            entity.ToTable("chat_turns");
            entity.HasKey(row => new { row.SessionId, row.Sequence });
            entity.Property(row => row.SessionId).HasColumnName("session_id");
            entity.Property(row => row.Sequence).HasColumnName("sequence");
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.Speaker).HasColumnName("speaker").HasMaxLength(16);
            entity.Property(row => row.Text).HasColumnName("text");
            entity.Property(row => row.At).HasColumnName("at");
            entity.HasOne<ChatSessionRow>().WithMany()
                .HasForeignKey(row => new { row.TenantId, row.SessionId }).HasPrincipalKey(session => new { session.TenantId, session.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(row => row.TenantId);
        });

        modelBuilder.Entity<TokenWindowRow>(entity =>
        {
            entity.ToTable("tenant_token_windows");
            entity.HasKey(row => new { row.TenantId, row.WindowStart });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.WindowStart).HasColumnName("window_start");
            entity.Property(row => row.Tokens).HasColumnName("tokens");
        });

        // Every key and unique index below leads with tenant_id, so a value one tenant picks (an
        // event ID, an idempotency key) can never collide with, or reveal, another tenant's
        // (CrossTenant/UniqueIndexTests checks every unique index in the database).
        modelBuilder.Entity<WebhookEventRow>(entity =>
        {
            entity.ToTable("webhook_events");
            entity.HasKey(row => new { row.TenantId, row.Id });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.EventId).HasColumnName("event_id").HasMaxLength(72);
            entity.Property(row => row.BookingId).HasColumnName("booking_id");
            entity.Property(row => row.DropOffDay).HasColumnName("drop_off_day").HasMaxLength(16);
            entity.Property(row => row.Status).HasColumnName("status").HasMaxLength(16);
            entity.Property(row => row.ReceivedAt).HasColumnName("received_at");
            entity.Property(row => row.ClaimedUntil).HasColumnName("claimed_until");
            entity.Property(row => row.ProcessedAt).HasColumnName("processed_at");
            entity.HasIndex(row => new { row.TenantId, row.EventId }).IsUnique();
            entity.HasIndex(row => new { row.TenantId, row.Status, row.ReceivedAt });
        });

        modelBuilder.Entity<BookingConfirmationRow>(entity =>
        {
            entity.ToTable("booking_confirmations");
            entity.HasKey(row => new { row.TenantId, row.SessionId });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.SessionId).HasColumnName("session_id");
            entity.Property(row => row.DropOffDay).HasColumnName("drop_off_day").HasMaxLength(16);
            entity.Property(row => row.EventId).HasColumnName("event_id").HasMaxLength(72);
            entity.Property(row => row.ConfirmedAt).HasColumnName("confirmed_at");
            entity.HasOne<ChatSessionRow>().WithMany()
                .HasForeignKey(row => new { row.TenantId, row.SessionId }).HasPrincipalKey(session => new { session.TenantId, session.Id })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BookingExportRow>(entity =>
        {
            entity.ToTable("booking_exports");
            entity.HasKey(row => new { row.TenantId, row.Id });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.Id).HasColumnName("id");
            entity.Property(row => row.Day).HasColumnName("day");
            entity.Property(row => row.Path).HasColumnName("path").HasMaxLength(1024);
            entity.Property(row => row.Rows).HasColumnName("rows");
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(row => new { row.TenantId, row.Day }).IsUnique();
        });

        modelBuilder.Entity<IdempotencyKeyRow>(entity =>
        {
            entity.ToTable("idempotency_keys");
            entity.HasKey(row => new { row.TenantId, row.Key });
            entity.Property(row => row.TenantId).HasColumnName("tenant_id").HasMaxLength(63);
            entity.Property(row => row.Key).HasColumnName("key").HasMaxLength(128);
            entity.Property(row => row.Fingerprint).HasColumnName("fingerprint");
            entity.Property(row => row.Reply).HasColumnName("reply");
            entity.Property(row => row.Phase).HasColumnName("phase").HasMaxLength(16);
            entity.Property(row => row.CreatedAt).HasColumnName("created_at");
            entity.Property(row => row.CompletedAt).HasColumnName("completed_at");
            entity.HasIndex(row => new { row.TenantId, row.CreatedAt });
        });

        // Every tenant-owned entity, now and later, gets the tenant filter.
        foreach (var type in modelBuilder.Model.GetEntityTypes().Where(type => typeof(ITenantOwned).IsAssignableFrom(type.ClrType)))
        {
            type.SetQueryFilter(TenantFilter(type.ClrType));
        }
    }

    // row => row.TenantId == this._tenantId, which EF Core evaluates per context instance.
    private LambdaExpression TenantFilter(Type type)
    {
        var row = Expression.Parameter(type, "row");
        var body = Expression.Equal(
            Expression.Property(row, nameof(ITenantOwned.TenantId)),
            Expression.Field(Expression.Constant(this), nameof(_tenantId)));
        return Expression.Lambda(body, row);
    }

    private void StampTenant()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantStamped>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            if (_tenantId.Length == 0)
            {
                throw new InvalidOperationException("Tenant data can only be written with a TenantContext.");
            }

            if (entry.State == EntityState.Added && entry.Entity.TenantId.Length == 0)
            {
                entry.Entity.TenantId = _tenantId;
            }

            if (entry.Entity.TenantId != _tenantId)
            {
                throw new InvalidOperationException("A row for another tenant can't be written with this TenantContext.");
            }
        }
    }
}
