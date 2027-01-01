using System.Text.Json;
using System.Threading.Channels;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// An event to record in the internal log (<c>PublishedEvents</c>): either a message (new / edited / deleted) or a
/// change of reaction (a C# 15 union).
/// </summary>
public sealed record GatewayEvent(EventPayload Payload)
{
    public GatewayEvent(MessageDto? Message = null, ReactionDto? Reaction = null)
        : this(Message is not null ? (EventPayload)Message : (EventPayload)Reaction!) { }

    public MessageDto? Message => Payload is MessageDto m ? m : null;

    public ReactionDto? Reaction => Payload is ReactionDto r ? r : null;

    /// <summary>The SSE event name / webhook header (see <see cref="EventKinds"/>).</summary>
    public string Kind => Payload switch
    {
        MessageDto => EventKinds.Message,
        ReactionDto => EventKinds.Reaction,
    };

    public string MessageId => Payload switch
    {
        MessageDto m => m.Id,
        ReactionDto r => r.MessageId,
    };

    public string ConversationId => Payload switch
    {
        MessageDto m => m.ConversationId,
        ReactionDto r => r.ConversationId,
    };

    public string ToJson() => Payload switch
    {
        MessageDto m => JsonSerializer.Serialize(m, ContractsJsonContext.Default.MessageDto),
        ReactionDto r => JsonSerializer.Serialize(r, ContractsJsonContext.Default.ReactionDto),
    };
}

/// <summary>
/// The "there is a new event" notification inside the process (ADR 0006): <c>MessageIngestor</c> writes an event to the
/// internal log and calls <see cref="Notify"/> after the commit; the SSE connections and the sinks wake up and read the
/// events after their own cursors from the log.
/// Notifications may be merged, or sent before someone subscribed, and no event is lost either way: the content always
/// comes from the log, and a notification only says "time to read".
/// </summary>
public sealed class GatewayEventBus
{
    private readonly Lock _lock = new();
    private readonly List<Channel<long>> _subscribers = [];

    public Subscription Subscribe()
    {
        // A capacity of 1, dropping the oldest: a subscriber that is not awake yet only needs to know that there is
        // something new, however many notifications there were.
        var channel = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_lock)
            _subscribers.Add(channel);
        return new Subscription(this, channel);
    }

    /// <summary>Every event up to number <paramref name="seq"/> is in the log.</summary>
    public void Notify(long seq)
    {
        lock (_lock)
            foreach (var channel in _subscribers)
                channel.Writer.TryWrite(seq);
    }

    private void Remove(Channel<long> channel)
    {
        lock (_lock)
            _subscribers.Remove(channel);
    }

    public sealed class Subscription(GatewayEventBus bus, Channel<long> channel) : IDisposable
    {
        /// <summary>
        /// The notifications received (the value is the newest number at that time). Normally use
        /// <see cref="WaitAsync"/>; tests use this to see whether there was one.
        /// </summary>
        public ChannelReader<long> Reader => channel.Reader;

        /// <summary>Waits until there is a new event (true) or <paramref name="timeout"/> has passed (false).</summary>
        public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            try
            {
                if (!await channel.Reader.WaitToReadAsync(wait.Token))
                    return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
            while (channel.Reader.TryRead(out _))
            {
            }
            return true;
        }

        public void Dispose()
        {
            bus.Remove(channel);
            channel.Writer.TryComplete();
        }
    }
}
