using Microsoft.EntityFrameworkCore;

namespace TeamsGateway.Gateway.Data;

/// <summary>
/// The gateway's model. What is created is the provider's subclass (<see cref="SqliteGatewayDbContext"/> /
/// <see cref="PostgresGatewayDbContext"/>): EF migrations are tied to a provider, and the context type tells which set
/// is meant (ADR 0009). The rest of the program still uses <c>IDbContextFactory&lt;GatewayDbContext&gt;</c>.
/// </summary>
public abstract class GatewayDbContext(DbContextOptions options) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // SQLite has no time type. EF's default is TEXT with an offset, which does not even support ORDER BY /
        // comparisons, so it is stored as Unix milliseconds (INTEGER).
        // Postgres uses its own timestamptz, but Npgsql only takes a DateTimeOffset with offset 0, so everything is
        // converted to UTC before it is written.
        if (Database.IsSqlite())
            builder.Properties<DateTimeOffset>().HaveConversion<UnixMillisecondsConverter>();
        else if (Database.IsNpgsql())
            builder.Properties<DateTimeOffset>().HaveConversion<UtcConverter>();
    }

    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<MessageEvent> MessageEvents => Set<MessageEvent>();
    public DbSet<MessageRevision> MessageRevisions => Set<MessageRevision>();
    public DbSet<PublishedEvent> PublishedEvents => Set<PublishedEvent>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<SecureValue> SecureValues => Set<SecureValue>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Conversation>().HasKey(c => c.Id);

        b.Entity<MessageEvent>(e =>
        {
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.ConversationId, m.SequenceId });
            e.HasIndex(m => m.ReceivedAt);
            e.HasIndex(m => new { m.SenderMri, m.ReceivedAt }); // to find the name of someone who reacted (from their latest message)
            e.HasOne(m => m.Conversation).WithMany(c => c.Messages).HasForeignKey(m => m.ConversationId);
        });

        b.Entity<MessageRevision>(e =>
        {
            e.HasKey(r => new { r.MessageId, r.Version });
            e.HasOne(r => r.Message).WithMany(m => m.Revisions).HasForeignKey(r => r.MessageId);
        });

        b.Entity<PublishedEvent>(e =>
        {
            e.HasKey(p => p.Seq);
            e.HasIndex(p => p.PublishedAt); // for removing old events regularly
            e.HasIndex(p => p.MessageId);   // SSE continuing with afterMessage looks up the event that first published the message
        });

        b.Entity<ApiKey>(e =>
        {
            e.HasKey(k => k.Id);
            e.HasIndex(k => k.KeyHash).IsUnique();
        });

        b.Entity<WebhookSubscription>(e =>
        {
            e.HasKey(w => w.Id);
            e.HasOne(w => w.ApiKey).WithMany(k => k.Webhooks).HasForeignKey(w => w.ApiKeyId);
            e.HasIndex(w => w.ConversationId);
        });

        b.Entity<SecureValue>().HasKey(s => s.Key);
    }
}

/// <summary>
/// The SQLite context (the default for local development), with its migrations in <c>Data/Migrations/Sqlite</c>.
/// </summary>
public sealed class SqliteGatewayDbContext(DbContextOptions<SqliteGatewayDbContext> options) : GatewayDbContext(options);

/// <summary>The Postgres context, with its migrations in <c>Data/Migrations/Postgres</c>.</summary>
public sealed class PostgresGatewayDbContext(DbContextOptions<PostgresGatewayDbContext> options) : GatewayDbContext(options);
