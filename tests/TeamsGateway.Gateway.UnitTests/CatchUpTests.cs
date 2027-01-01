using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Apis;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>Catches up from the internal event log: by event sequence number, not message id.</summary>
public class CatchUpTests
{
    private const string Conv = "19:x@thread.v2";

    private static MessageDto Msg(string id, long version, string content) =>
        new(id, Conv, "8:me", "me", "Text", content, 1, DateTimeOffset.UtcNow, version);

    /// <summary>Two new messages A and B, then an edit of A, all published → sequence numbers 1, 2, 3.</summary>
    private static async Task SeedAsync(TestDb db)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var ctx = db.CreateDbContext())
        {
            ctx.Conversations.Add(new Conversation { Id = Conv, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync(ct);
        }
        var ingestor = new MessageIngestor(db, new GatewayEventBus());
        await ingestor.UpsertAsync(Msg("100", 100, "A"), "{}", publish: true, ct);
        await ingestor.UpsertAsync(Msg("200", 200, "B"), "{}", publish: true, ct);
        await ingestor.UpsertAsync(Msg("100", 300, "A 改過"), "{}", publish: true, ct);
    }

    [Fact]
    public async Task Replays_events_after_the_sequence()
    {
        using var db = new TestDb();
        await SeedAsync(db);

        var missed = await EventLog.ReadAfterAsync(db, 1, limit: 500, TestContext.Current.CancellationToken);

        Assert.Equal([2L, 3L], missed.Select(e => e.Seq));
        Assert.Equal(["200", "100"], missed.Select(e => e.MessageId)); // an edit is a new event, so it comes after
    }

    [Fact]
    public async Task Edit_as_last_event_replays_nothing_older()
    {
        // Anchoring on a message id, as before, went back to the original time when the last event was an edit of an old message, and sent everything after it again
        using var db = new TestDb();
        await SeedAsync(db);

        Assert.Empty(await EventLog.ReadAfterAsync(db, 3, limit: 500, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Limit_bounds_one_batch()
    {
        using var db = new TestDb();
        await SeedAsync(db);

        var batch = await EventLog.ReadAfterAsync(db, 0, limit: 2, TestContext.Current.CancellationToken);

        Assert.Equal([1L, 2L], batch.Select(e => e.Seq));
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData(null, 3)]            // not given → start from now
    [InlineData("", 3)]
    [InlineData("garbage", 3)]
    [InlineData("-1", 3)]
    [InlineData("1792527319389", 3)] // a message id given as a sequence number: above the highest one, so it can't be a cursor (or every later event would count as delivered)
    public async Task Start_cursor_falls_back_to_now_unless_valid(string? lastEventId, long expected)
    {
        using var db = new TestDb();
        await SeedAsync(db);

        Assert.Equal(expected, await EventsApi.StartCursorAsync(db, lastEventId, afterMessage: null, chats: null, TestContext.Current.CancellationToken));
    }

    // A subscriber restarts: it has no sequence number but knows the last message it forwarded → catch up from when that one was first published (A's edit and B are both sent again)
    [Theory]
    [InlineData(null, "100", 1)]
    [InlineData(null, "200", 2)]
    [InlineData(null, "unknown", 3)] // not found (too old, cleaned up) → start from now
    [InlineData("2", "100", 2)]      // a valid sequence number takes precedence
    public async Task Start_cursor_can_resume_after_a_message(string? lastEventId, string afterMessage, long expected)
    {
        using var db = new TestDb();
        await SeedAsync(db);

        Assert.Equal(expected, await EventsApi.StartCursorAsync(db, lastEventId, afterMessage, chats: null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Start_cursor_is_zero_on_empty_log()
    {
        using var db = new TestDb();
        Assert.Equal(0, await EventsApi.StartCursorAsync(db, null, afterMessage: null, chats: null, TestContext.Current.CancellationToken));
    }
}
