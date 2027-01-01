using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class MessageWindowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 26, 9, 0, 0, TimeSpan.Zero);

    // Sent at T0 + minutes; version defaults to the send time (never touched), and an edited one has the version given
    private static MessageDto Msg(int minutes, long? version = null, string type = "RichText/Html")
    {
        var at = T0.AddMinutes(minutes);
        var ms = at.ToUnixTimeMilliseconds();
        return new MessageDto(ms.ToString(), "19:abc@thread.v2", "8:live:a", "A", type, $"m{minutes}", minutes, at, version ?? ms);
    }

    private static long VersionAt(int minutes) => T0.AddMinutes(minutes).ToUnixTimeMilliseconds();

    // Messages in the range come back from oldest to newest by send time; system messages (someone was added, and so on) don't count
    [Fact]
    public void Collects_text_messages_in_range_oldest_first()
    {
        var collector = new MessageWindowCollector(since: T0.AddMinutes(10), until: T0.AddMinutes(40), limit: 50);

        var done = collector.Add([Msg(50), Msg(30), Msg(25, type: "ThreadActivity/AddMember"), Msg(20), Msg(5)]);
        var window = collector.Build(reachedTop: false);

        Assert.True(done); // m5's version is already older than since
        Assert.Equal(["m20", "m30"], window.Messages.Select(m => m.Content));
        Assert.False(window.More);
    }

    // chatsvc sorts by version: an old message that was edited comes early. Its send time before since is no reason to stop, because there are more in the range after it
    [Fact]
    public void Edited_old_message_on_first_page_does_not_stop_paging()
    {
        var collector = new MessageWindowCollector(since: T0.AddMinutes(10), until: null, limit: 50);

        var done = collector.Add([Msg(1, version: VersionAt(60)), Msg(40)]);
        Assert.False(done);
        done = collector.Add([Msg(20), Msg(2)]);
        var window = collector.Build(reachedTop: false);

        Assert.True(done);
        Assert.Equal(["m20", "m40"], window.Messages.Select(m => m.Content));
    }

    // Over the limit: keep the newest, and say there are older ones in the range
    [Fact]
    public void Keeps_newest_limit_and_reports_more()
    {
        var collector = new MessageWindowCollector(since: null, until: null, limit: 2);

        var done = collector.Add([Msg(30), Msg(20), Msg(10)]);
        var window = collector.Build(reachedTop: false);

        Assert.True(done); // there are already 2, and the third's version is older than the second newest, so nothing after it can get in
        Assert.Equal(["m20", "m30"], window.Messages.Select(m => m.Content));
        Assert.True(window.More);
    }

    // Stopped with exactly limit messages (none cut off), but reached neither since nor the top: there may be older ones in the range
    [Fact]
    public void Exactly_limit_without_reaching_since_reports_more()
    {
        var collector = new MessageWindowCollector(since: null, until: T0.AddMinutes(25), limit: 2);

        Assert.False(collector.Add([Msg(40), Msg(20), Msg(15)]));
        Assert.True(collector.Add([Msg(12, type: "ThreadActivity/AddMember")]));
        var window = collector.Build(reachedTop: false);

        Assert.Equal(["m15", "m20"], window.Messages.Select(m => m.Content));
        Assert.True(window.More);
    }

    // Paged to the top of the chat: nothing older
    [Fact]
    public void Reaching_the_top_means_no_more()
    {
        var collector = new MessageWindowCollector(since: null, until: null, limit: 10);

        collector.Add([Msg(30), Msg(20)]);
        var window = collector.Build(reachedTop: true);

        Assert.Equal(2, window.Messages.Count);
        Assert.False(window.More);
    }

    // At or after until is left out; paging back with the time of the oldest message as until repeats nothing
    [Fact]
    public void Until_is_exclusive()
    {
        var collector = new MessageWindowCollector(since: null, until: T0.AddMinutes(20), limit: 10);

        collector.Add([Msg(30), Msg(20), Msg(10)]);
        var window = collector.Build(reachedTop: true);

        Assert.Equal(["m10"], window.Messages.Select(m => m.Content));
    }
}
