using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// The text messages in a range of time, by the time they were sent, oldest first.
/// <c>More</c>: there may be older ones in the range that are not returned (cut by limit, or the page limit was reached
/// before the start of the range).
/// </summary>
public sealed record MessageWindow(IReadOnlyList<MessageDto> Messages, bool More);

/// <summary>
/// Collects the text messages in [since, until) from chatsvc, page by page from new to old, keeps the newest limit
/// ones, and decides when no more pages are needed.
/// chatsvc sorts each page by version (the time of the last change), newest first, not by when they were sent: an old
/// message that was edited or reacted to comes up front.
/// A version is never earlier than the time it was sent, so once the versions are older than some time, nothing sent
/// after that time can follow. When to stop goes by version, never by time.
/// </summary>
internal sealed class MessageWindowCollector(DateTimeOffset? since, DateTimeOffset? until, int limit)
{
    private readonly List<MessageDto> _candidates = [];
    private bool _coveredSince;

    /// <summary>
    /// Takes a page; true means the range has no more messages that could be among the first limit, so no more pages
    /// are needed.
    /// </summary>
    public bool Add(IReadOnlyList<MessageDto> page)
    {
        foreach (var m in page)
            if (MessageTypes.IsSupported(m.Type) && (since is null || m.Time >= since) && (until is null || m.Time < until))
                _candidates.Add(m);

        // Version 0 could not be parsed, so it decides nothing.
        var versions = page.Where(m => m.Version > 0).Select(m => m.Version).ToList();
        if (versions.Count == 0)
            return false;
        var oldest = versions.Min();
        if (since is { } s && oldest < s.ToUnixTimeMilliseconds())
        {
            _coveredSince = true;
            return true;
        }
        // There are limit messages already: once a version is older than the limit-th newest of them, nothing that
        // follows can be among the first limit.
        return _candidates.Count >= limit && oldest < KthNewest().ToUnixTimeMilliseconds();
    }

    /// <param name="reachedTop">The chat's oldest page has been reached.</param>
    public MessageWindow Build(bool reachedTop)
    {
        var newest = _candidates.DistinctBy(m => m.Id).OrderByDescending(m => m.Time).ToList();
        var more = newest.Count > limit || (!reachedTop && !_coveredSince);
        return new MessageWindow(newest.Take(limit).Reverse().ToList(), more);
    }

    private DateTimeOffset KthNewest() => _candidates.Select(m => m.Time).OrderByDescending(t => t).ElementAt(limit - 1);
}
