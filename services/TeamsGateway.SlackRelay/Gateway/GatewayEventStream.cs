using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TeamsGateway.Contracts;

namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// An SSE event: either a message or a change of reaction (a C# 15 union). <see cref="Id"/> is the gateway's event
/// number, given back as <c>Last-Event-ID</c> when reconnecting.
/// </summary>
public readonly record struct StreamEvent(string? Id, EventPayload Payload)
{
    public StreamEvent(string? id, MessageDto? message = null, ReactionDto? reaction = null)
        : this(id, message is not null ? (EventPayload)message : (EventPayload)reaction!) { }

    public MessageDto? Message => Payload is MessageDto m ? m : null;
    public ReactionDto? Reaction => Payload is ReactionDto r ? r : null;
}

/// <summary>
/// Connects to the gateway's <c>GET /v1/events</c> (SSE) and parses it into <see cref="StreamEvent"/>s.
/// One connection yields until it breaks; reconnecting and resuming with <c>Last-Event-ID</c> are up to the caller
/// (<see cref="SseEventSource"/>).
/// </summary>
public sealed class GatewayEventStream(HttpClient http, ILogger<GatewayEventStream> logger, TimeSpan? idleTimeout = null)
{
    // The gateway sends a heartbeat every 20s when idle: nothing at all for this long = the connection is half dead
    // (the other side sleeps / a NAT cut it), so throw for the caller to reconnect.
    // Without this, a half-open TCP connection would leave ReadLineAsync hanging forever, and the relay would silently
    // stop.
    private readonly TimeSpan _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);

    private volatile bool _connected;

    /// <summary>
    /// Connected to the gateway's SSE right now (for <c>/health</c>). A half-dead connection throws after the idle
    /// timeout at most and turns this to false, so it does not stay true.
    /// </summary>
    public bool Connected => _connected;

    /// <param name="afterMessage">Without <paramref name="lastEventId"/> (right after a restart), resume after this
    /// Teams message.</param>
    public async IAsyncEnumerable<StreamEvent> ConnectAsync(
        string? chats, string? lastEventId, string? afterMessage, [EnumeratorCancellation] CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(chats))
            query.Add("chats=" + Uri.EscapeDataString(chats));
        if (string.IsNullOrEmpty(lastEventId) && !string.IsNullOrEmpty(afterMessage))
            query.Add("afterMessage=" + Uri.EscapeDataString(afterMessage));
        var url = query.Count == 0 ? "/v1/events" : "/v1/events?" + string.Join('&', query);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        if (!string.IsNullOrEmpty(lastEventId))
            req.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        logger.LogInformation("Connected to the gateway SSE stream (chats={Chats})", chats ?? "all");
        _connected = true;
        try
        {
            string? eventType = null;
            string? eventId = null;
            var data = new StringBuilder();

            while (!ct.IsCancellationRequested)
            {
                string? line;
                // Each read has its own timer: only the time spent waiting for the gateway counts, not how long the
                // caller takes to handle a message (uploading images to Slack and so on).
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(_idleTimeout);
                try
                {
                    line = await reader.ReadLineAsync(idle.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"No data from the gateway SSE for {_idleTimeout.TotalSeconds:0}s (not even a heartbeat); treating it as disconnected");
                }
                if (line is null)
                    break; // the other side closed the connection

                if (line.Length == 0)
                {
                    // The end of an event: it is complete.
                    var parsed = data.Length == 0 ? null : eventType switch
                    {
                        EventKinds.Message when TryParse(data.ToString(), ContractsJsonContext.Default.MessageDto) is { } message => new StreamEvent(eventId, message),
                        EventKinds.Reaction when TryParse(data.ToString(), ContractsJsonContext.Default.ReactionDto) is { } reaction => new StreamEvent(eventId, reaction),
                        _ => (StreamEvent?)null, // an unknown kind of event: skip it
                    };
                    eventType = null;
                    eventId = null;
                    data.Clear();
                    if (parsed is { } evt)
                        yield return evt;
                    continue;
                }

                if (line.StartsWith("event:", StringComparison.Ordinal))
                    eventType = line["event:".Length..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                    data.Append(line["data:".Length..].TrimStart());
                else if (line.StartsWith("id:", StringComparison.Ordinal))
                    eventId = line["id:".Length..].Trim(); // the event number, not the message id (which an edit reuses)
            }
        }
        finally
        {
            _connected = false;
        }
    }

    private T? TryParse<T>(string json, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Could not parse SSE data; skipping it");
            return null;
        }
    }
}
