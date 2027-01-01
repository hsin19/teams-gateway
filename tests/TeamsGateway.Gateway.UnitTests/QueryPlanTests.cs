using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>
/// Queries that run often on tables that keep growing have to use an index: SQLite's <c>EXPLAIN QUERY PLAN</c> shows whether they look it up (<c>SEARCH</c>) or walk through everything (<c>SCAN</c>).
/// </summary>
public class QueryPlanTests
{
    // Every reaction looks up the name of whoever added it: MessageEvents is never cleaned up, so scanning it all would get slower and slower
    [Fact]
    public async Task Reactor_name_lookup_uses_an_index()
    {
        using var db = new TestDb();
        await using var ctx = db.CreateDbContext();

        var plan = await PlanAsync(ctx, MessageIngestor.LatestSenderNameQuery(ctx, "8:alice"));

        AssertSeeks(plan);
    }

    // SSE resuming with afterMessage (every time the relay restarts): finds the first event of a message by its Teams message id
    [Fact]
    public async Task Event_lookup_by_message_id_uses_an_index()
    {
        using var db = new TestDb();
        await using var ctx = db.CreateDbContext();

        var plan = await PlanAsync(ctx, ctx.PublishedEvents.Where(e => e.MessageId == "1792640000000").Select(e => e.Seq));

        AssertSeeks(plan);
    }

    /// <summary>Every step is an index lookup (SEARCH), not a walk through a whole table or index (SCAN; EF gives the tables aliases, so their names aren't compared).</summary>
    private static void AssertSeeks(string plan) =>
        Assert.DoesNotContain(plan.Split('\n'), step => step.StartsWith("SCAN", StringComparison.Ordinal));

    private static async Task<string> PlanAsync<T>(GatewayDbContext ctx, IQueryable<T> query)
    {
        var ct = TestContext.Current.CancellationToken;
        await ctx.Database.OpenConnectionAsync(ct);
        await using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var details = new List<string>();
        while (await reader.ReadAsync(ct))
            details.Add(reader.GetString(reader.GetOrdinal("detail")));
        return string.Join("\n", details);
    }
}
