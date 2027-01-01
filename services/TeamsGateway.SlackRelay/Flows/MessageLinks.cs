using System.Collections.Concurrent;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// Remembers which Slack message each relayed Teams message became (channel + ts + current text / version + the Slack
/// file ids of its images), to (1) link a reply back to the message it quotes, and (2) update in place on an edit +
/// keep the old version (with its images) in the thread.
/// In memory only; on a restart <c>RelayWorker</c> rebuilds it from the Slack message metadata in each channel's recent
/// history (which has the Teams id), so it needs no local file: Slack itself is the source of truth.
/// </summary>
public sealed class MessageLinks
{
    /// <summary>
    /// How long to remember: longer than what a restart loads back (24h by default), so that in a long run an edit of
    /// an older message still updates in place; anything older is dropped, so memory does not keep growing.
    /// </summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private const int PruneEvery = 500;

    private readonly ConcurrentDictionary<string, SlackRef> _byTeamsId = new();
    private int _sincePrune;

    public void Remember(string teamsMessageId, string channel, string ts, string text, long? version, IReadOnlyList<string>? images = null,
        string? chat = null, bool byBot = true)
    {
        _byTeamsId[teamsMessageId] = new SlackRef(channel, ts, text, version, images ?? [], chat, byBot);
        if (Interlocked.Increment(ref _sincePrune) >= PruneEvery)
        {
            Interlocked.Exchange(ref _sincePrune, 0);
            PruneOlderThan(DateTimeOffset.UtcNow - MaxAge);
        }
    }

    /// <summary>Drops the links whose Slack message (by its ts) is older than <paramref name="cutoff"/>.</summary>
    internal void PruneOlderThan(DateTimeOffset cutoff)
    {
        foreach (var (teamsId, slackRef) in _byTeamsId)
            if (PostedAt(slackRef.Ts) < cutoff)
                _byTeamsId.TryRemove(teamsId, out _);
    }

    /// <summary>
    /// The id of the last Teams message passed on (the newest on Slack); after a restart without an event number,
    /// relaying resumes after it.
    /// Messages a person sent from Slack do not count (ADR 0012): they may be recorded before the resume point is
    /// decided (someone pressed Send right after startup), and counting them would skip what came in Teams while it was
    /// down.
    /// </summary>
    public string? NewestTeamsId()
    {
        string? newest = null;
        var newestAt = DateTimeOffset.MinValue;
        foreach (var (teamsId, slackRef) in _byTeamsId)
        {
            if (!slackRef.ByBot)
                continue;
            var at = PostedAt(slackRef.Ts);
            if (at != DateTimeOffset.MaxValue && at > newestAt)
                (newest, newestAt) = (teamsId, at);
        }
        return newest;
    }

    /// <summary>
    /// A Slack ts (<c>1729000000.000100</c>) is Unix seconds; one that cannot be read counts as very new, and is not
    /// removed.
    /// </summary>
    private static DateTimeOffset PostedAt(string ts) =>
        double.TryParse(ts, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
            : DateTimeOffset.MaxValue;

    public SlackRef? Lookup(string teamsMessageId) =>
        _byTeamsId.TryGetValue(teamsMessageId, out var slackRef) ? slackRef : null;

    public int Count => _byTeamsId.Count;

    /// <summary>
    /// <paramref name="Version"/>: which Teams version is shown now (a timestamp in milliseconds). Always there for
    /// what the bot relayed; null for a message sent from Slack whose Teams version has not been seen yet.
    /// <paramref name="Images"/>: the Slack file ids used in this message's image blocks (what is loaded back on a
    /// restart only has text, so this is empty then).
    /// <paramref name="Chat"/>: the chat the Teams message is in.
    /// <paramref name="ByBot"/>: false = the link is to a message a person posted at the top level in Slack and sent to
    /// Teams (ADR 0012), which the bot cannot change.
    /// </summary>
    public readonly record struct SlackRef(string Channel, string Ts, string Text, long? Version, IReadOnlyList<string> Images,
        string? Chat = null, bool ByBot = true);
}
