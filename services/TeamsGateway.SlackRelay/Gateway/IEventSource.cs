using System.Runtime.CompilerServices;

namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// Where the relay's events come from (ADR 0006): <c>Relay:Source</c> decides whether SSE or a broker is behind it, and
/// the caller only relays.
/// The agreement is that taking the next one = the last one is done: that is when the source moves its own cursor
/// (SSE's <c>Last-Event-ID</c>, a broker's commit).
/// Reconnecting and backing off are in the source too, so the caller gets a stream that never breaks. The order is only
/// guaranteed within one chat.
/// </summary>
public interface IEventSource
{
    /// <param name="chats">Only these Teams chats; null = all.</param>
    /// <param name="resumeAfter">Right after startup, when the source has no cursor of its own, resume after this Teams
    /// message; null = from now.</param>
    IAsyncEnumerable<StreamEvent> ReadAsync(IReadOnlyCollection<string>? chats, string? resumeAfter, CancellationToken ct);

    /// <summary>
    /// Whether it is connected to the source right now (for <c>/health</c>): false both before reading starts and while
    /// backing off after a break.
    /// </summary>
    bool Connected { get; }
}

/// <summary>
/// Takes events from the gateway's SSE (<c>/v1/events</c>). The cursor is <c>Last-Event-ID</c> (the number of the last
/// event that is done), which a reconnect after a break gives back;
/// right after startup, without a number yet, it resumes after the Teams message the caller gives
/// (<c>afterMessage</c>). The caller removes duplicates of events sent again, by version / number.
/// </summary>
public sealed class SseEventSource(GatewayEventStream stream, ILogger<SseEventSource> logger) : IEventSource
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    public bool Connected => stream.Connected;

    /// <summary>How long to wait before the first reconnect after a break (shortened in tests).</summary>
    internal TimeSpan FirstBackoff { get; init; } = MinBackoff;

    public async IAsyncEnumerable<StreamEvent> ReadAsync(IReadOnlyCollection<string>? chats, string? resumeAfter, [EnumeratorCancellation] CancellationToken ct)
    {
        var filter = chats is { Count: > 0 } ? string.Join(',', chats) : null;
        string? lastId = null;
        var backoff = FirstBackoff;

        while (!ct.IsCancellationRequested)
        {
            await using (var events = stream.ConnectAsync(filter, lastId, resumeAfter, ct).GetAsyncEnumerator(ct))
            {
                while (true)
                {
                    StreamEvent evt;
                    try
                    {
                        if (!await events.MoveNextAsync())
                            break; // the other side closed the connection: back off and reconnect as usual
                        evt = events.Current;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        yield break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Gateway SSE connection dropped; reconnecting in {Seconds}s", backoff.TotalSeconds);
                        break;
                    }
                    backoff = FirstBackoff; // something arrives, so the backoff starts over
                    yield return evt;
                    lastId = evt.Id ?? lastId; // the caller taking the next one = this one is done (or given up), and only then does it move
                }
            }

            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }
}
