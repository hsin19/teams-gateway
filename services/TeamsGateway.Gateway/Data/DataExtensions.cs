using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace TeamsGateway.Gateway.Data;

public static class DataExtensions
{
    /// <summary>
    /// Registers the gateway's database (ADR 0008). <c>Gateway:Database:Provider</c> picks the provider:
    /// <c>Sqlite</c> (the default) takes <c>ConnectionStrings:gateway</c>, or else the file in <c>Gateway:DataDir</c>
    /// (by default <c>.data</c> under the content root);
    /// <c>Postgres</c> always needs <c>ConnectionStrings:gateway</c>, and a database that only the gateway uses (see
    /// <see cref="MigrateAsync"/>).
    /// </summary>
    public static IHostApplicationBuilder AddGatewayDatabase(this IHostApplicationBuilder builder)
    {
        var provider = builder.Configuration.GetValue("Gateway:Database:Provider", DatabaseProvider.Sqlite);
        var connectionString = builder.Configuration.GetConnectionString("gateway");

        if (provider == DatabaseProvider.Postgres)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("Gateway:Database:Provider is Postgres but ConnectionStrings:gateway is not set");
            AddFactory<PostgresGatewayDbContext>(builder.Services, options => options.UseNpgsql(connectionString));
        }
        else
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                var dataDir = builder.Configuration["Gateway:DataDir"]
                    ?? Path.Combine(builder.Environment.ContentRootPath, ".data");
                Directory.CreateDirectory(dataDir);
                connectionString = $"Data Source={Path.Combine(dataDir, "gateway.db")}";
            }
            AddFactory<SqliteGatewayDbContext>(builder.Services, options => options.UseSqlite(connectionString));
        }

        builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("db");
        return builder;
    }

    // Background work and HTTP endpoints all use the factory and get short-lived contexts; at this low traffic no
    // pooling is needed.
    // What is registered is the provider's subclass (each has its own migrations); outside it is still
    // IDbContextFactory<GatewayDbContext>.
    private static void AddFactory<TContext>(IServiceCollection services, Action<DbContextOptionsBuilder> configure)
        where TContext : GatewayDbContext
    {
        services.AddDbContextFactory<TContext>(configure);
        services.AddSingleton<IDbContextFactory<GatewayDbContext>>(sp =>
            new BaseContextFactory<TContext>(sp.GetRequiredService<IDbContextFactory<TContext>>()));
    }

    /// <summary>Brings the database up to the newest migration at startup (see <see cref="MigrateAsync"/>).</summary>
    public static Task MigrateGatewayDatabaseAsync(this IServiceProvider services, CancellationToken ct = default) =>
        MigrateAsync(services.GetRequiredService<IDbContextFactory<GatewayDbContext>>(), ct);

    /// <summary>
    /// Applies the migrations that have not run yet (ADR 0009): a new database is built by all of them, an old one is
    /// upgraded in place and keeps its login cookies and API keys.
    /// On a database that has tables but no migration records they would fail with "table already exists", so it stops
    /// and says how to connect it: it was made with EnsureCreated before migrations were introduced, or it is a
    /// Postgres database shared with another service (the gateway needs its own).
    /// </summary>
    internal static async Task MigrateAsync(IDbContextFactory<GatewayDbContext> factory, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (await creator.ExistsAsync(ct) && await creator.HasTablesAsync(ct) && !(await db.Database.GetAppliedMigrationsAsync(ct)).Any())
            throw new InvalidOperationException(
                $"The database ({db.Database.GetDbConnection().DataSource}) has tables but no migration history: " +
                "it was created by EnsureCreated before migrations were introduced, or the Postgres database is shared with another service. " +
                "If the schema matches the baseline, insert a baseline history row to continue (see docs/adr/0009); " +
                "otherwise recreate the database and bootstrap again.");
        await db.Database.MigrateAsync(ct);
    }
}

/// <summary>Uses the factory of a provider's subclass as an <c>IDbContextFactory&lt;GatewayDbContext&gt;</c>.</summary>
internal sealed class BaseContextFactory<TContext>(IDbContextFactory<TContext> inner) : IDbContextFactory<GatewayDbContext>
    where TContext : GatewayDbContext
{
    public GatewayDbContext CreateDbContext() => inner.CreateDbContext();

    public async Task<GatewayDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        await inner.CreateDbContextAsync(cancellationToken);
}
