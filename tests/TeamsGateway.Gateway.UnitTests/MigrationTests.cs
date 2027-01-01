using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>The schema uses EF migrations (ADR 0009), a set each for SQLite and Postgres: a changed model without a generated migration has to fail here.</summary>
public class MigrationTests
{
    // Forgot tools/db-migration.sh add: both providers have to keep up with the model
    [Fact]
    public void Migrations_are_up_to_date_with_the_model()
    {
        using var sqlite = new SqliteDesignTimeFactory().CreateDbContext([]);
        using var postgres = new PostgresDesignTimeFactory().CreateDbContext([]); // only compares the model, doesn't connect to a DB

        Assert.False(sqlite.Database.HasPendingModelChanges(), "SQLite migrations are behind the model: run tools/db-migration.sh add <Name>");
        Assert.False(postgres.Database.HasPendingModelChanges(), "Postgres migrations are behind the model: run tools/db-migration.sh add <Name>");
    }

    // A new DB is created by the migrations; running them again on an up-to-date one does nothing (every startup does)
    [Fact]
    public async Task Fresh_database_is_migrated_and_migrating_again_is_a_no_op()
    {
        using var db = new TestDb(); // already ran once when it was created
        var ct = TestContext.Current.CancellationToken;

        await DataExtensions.MigrateAsync(db, ct);

        await using var ctx = db.CreateDbContext();
        Assert.Contains((await ctx.Database.GetAppliedMigrationsAsync(ct)), m => m.EndsWith("_InitialCreate", StringComparison.Ordinal));
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(ct));
    }

    // A DB made by EnsureCreated before migrations were introduced has tables but no record: applying them would hit "table already exists", so stop and say how to adopt it
    [Fact]
    public async Task Database_created_without_migrations_refuses_with_instructions()
    {
        using var db = new TestDb(migrate: false);
        var ct = TestContext.Current.CancellationToken;
        await using (var ctx = db.CreateDbContext())
            await ctx.Database.EnsureCreatedAsync(ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DataExtensions.MigrateAsync(db, ct));

        Assert.Contains("baseline history row", ex.Message);
    }
}
