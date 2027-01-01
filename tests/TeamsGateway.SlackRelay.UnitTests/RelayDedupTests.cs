using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>A relayed message comes again: only a really new version updates it and keeps the old text in the thread; a repeat (catch-up after a disconnect) changes nothing.</summary>
public class RelayDedupTests
{
    private static MessageDto Msg(long version, bool edited = false, bool deleted = false) =>
        new("1792640000000", "19:x@thread.v2", "8:me", "me", "Text", "hi", 1, DateTimeOffset.UtcNow, version, edited, deleted);

    [Fact]
    public void Same_version_is_a_replay() =>
        Assert.False(RelayWorker.IsNewer(Msg(1792640000000), 1792640000000));

    [Fact]
    public void Older_version_is_a_replay() =>
        Assert.False(RelayWorker.IsNewer(Msg(1792640000000), 1792640480711));

    [Fact]
    public void Higher_version_is_an_edit() =>
        Assert.True(RelayWorker.IsNewer(Msg(1792640480711, edited: true), 1792640000000));

    // A message sent from Slack has no version recorded yet: only its edited / deleted flags count
    [Fact]
    public void Unknown_shown_version_needs_edit_or_delete_marker()
    {
        Assert.False(RelayWorker.IsNewer(Msg(1792640000000), null));
        Assert.True(RelayWorker.IsNewer(Msg(1792640480711, edited: true), null));
        Assert.True(RelayWorker.IsNewer(Msg(1792640480711, deleted: true), null));
    }
}
