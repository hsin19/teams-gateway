using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>The watermark for filling gaps after a restart / sleep: only a complete sync moves it, and a single new message that arrives first must not make it skip the gap.</summary>
public class SyncWatermarkTests
{
    private const string Conv = "19:x@thread.v2";
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Window = Now.AddDays(-7);

    private static async Task AddConversationAsync(TestDb db, DateTimeOffset? syncedThrough)
    {
        await using var ctx = db.CreateDbContext();
        ctx.Conversations.Add(new Conversation { Id = Conv, Subscribed = true, SyncedThrough = syncedThrough, UpdatedAt = Now });
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Gap_starts_at_watermark_even_if_a_newer_message_arrived_first()
    {
        // Down for an hour; after the restart Trouter pushes a new message first. Starting from the newest stored message, as before, → that hour is skipped
        using var db = new TestDb();
        await AddConversationAsync(db, Now.AddHours(-1));
        await using (var ctx = db.CreateDbContext())
        {
            ctx.MessageEvents.Add(new MessageEvent { Id = "1", ConversationId = Conv, ComposeTime = Now, RawJson = "{}" });
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (since, isGap) = await Backfiller.ResolveSinceAsync(db, Conv, Window, TestContext.Current.CancellationToken);

        Assert.Equal(Now.AddHours(-1), since);
        Assert.True(isGap);
    }

    [Fact]
    public async Task Never_synced_fills_window_without_publishing()
    {
        using var db = new TestDb();
        await AddConversationAsync(db, syncedThrough: null);

        var (since, isGap) = await Backfiller.ResolveSinceAsync(db, Conv, Window, TestContext.Current.CancellationToken);

        Assert.Equal(Window, since);
        Assert.False(isGap);
    }

    [Fact]
    public async Task Watermark_older_than_window_fills_window_without_publishing()
    {
        using var db = new TestDb();
        await AddConversationAsync(db, Window.AddDays(-1));

        var (since, isGap) = await Backfiller.ResolveSinceAsync(db, Conv, Window, TestContext.Current.CancellationToken);

        Assert.Equal(Window, since);
        Assert.False(isGap);
    }

    [Fact]
    public async Task MarkSynced_only_moves_forward()
    {
        using var db = new TestDb();
        await AddConversationAsync(db, Now);
        var ct = TestContext.Current.CancellationToken;

        await Backfiller.MarkSyncedAsync(db, Conv, Now.AddMinutes(-5), ct);
        await using (var ctx = db.CreateDbContext())
            Assert.Equal(Now, (await ctx.Conversations.SingleAsync(ct)).SyncedThrough);

        await Backfiller.MarkSyncedAsync(db, Conv, Now.AddMinutes(5), ct);
        await using (var ctx = db.CreateDbContext())
            Assert.Equal(Now.AddMinutes(5), (await ctx.Conversations.SingleAsync(ct)).SyncedThrough);
    }

    [Theory]
    [InlineData(null, true)]   // never synced
    [InlineData(-60, true)]    // asleep for an hour: polling only looks back 15 minutes, which isn't enough
    [InlineData(-14, false)]
    [InlineData(-1, false)]
    public void Poll_backfills_when_watermark_is_beyond_lookback(int? minutesAgo, bool expected) =>
        Assert.Equal(expected, PollService.NeedsBackfill(minutesAgo is { } m ? Now.AddMinutes(m) : null, Now));
}
