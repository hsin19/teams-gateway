using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;

namespace TeamsGateway.Gateway.Apis;

/// <summary>
/// <c>/v1/events</c>: the SSE event stream. Subscribers stay connected to get new messages live, as in Slack's Socket
/// Mode. Needs an API key.
/// The SSE event id is <see cref="PublishedEvent.Seq"/> (not the message id, which an edit reuses).
/// The cursor is at the client (ADR 0006): events are always read from the internal log, after the cursor, and the bus
/// only wakes it up; a reconnect with <c>Last-Event-ID</c> reads on from there.
/// </summary>
public static class EventsApi
{
    private const int ReplayBatch = 500;

    public static void MapEventsApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/events", async (
            HttpContext http,
            GatewayEventBus bus,
            IDbContextFactory<GatewayDbContext> factory,
            ApiKeyService keys,
            CurrentUser user,
            IOptions<GatewayOptions> options,
            IHostApplicationLifetime lifetime,
            CancellationToken ct,
            string? chats = null,
            string? afterMessage = null) =>
        {
            using var stopping = lifetime.ApplicationStopping.Register(http.Abort);

            var apiKeyId = user.ApiKeyId;
            var heartbeat = TimeSpan.FromSeconds(Math.Max(1, options.Value.SseHeartbeatSeconds));
            var filter = chats?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet();
            var access = ChatAccess.Of(http.User);
            // Asking for a chat that is out of reach gets a clear answer: filtered out silently, it would just look
            // like a chat where nobody ever says anything.
            if (filter?.FirstOrDefault(id => !access.Allows(id)) is { } denied)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await http.Response.WriteAsJsonAsync(new ApiError(ChatAccess.Denied(denied)), ContractsJsonContext.Default.ApiError, cancellationToken: ct);
                return;
            }
            bool Wanted(string conversationId) => access.Allows(conversationId) && (filter is not { Count: > 0 } || filter.Contains(conversationId));

            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";

            // The cursor = the number processed so far. Subscribe first, then read the log: an event written after the
            // read is then sure to come with a notification.
            var cursor = await StartCursorAsync(factory, http.Request.Headers["Last-Event-ID"].ToString(), afterMessage, access.Narrow(null), ct);
            using var subscription = bus.Subscribe();

            // Flush the header right away (an SSE comment), so a subscriber knows the connection works as soon as it
            // connects, without waiting for the first message.
            await http.Response.WriteAsync(": ok\n\n", ct);
            await http.Response.Body.FlushAsync(ct);

            var lastBeat = DateTimeOffset.UtcNow;
            while (true)
            {
                // Read the log up to the newest: catching up on connecting and live events on a notification are both
                // this step, so merged notifications lose nothing.
                cursor = await ReplayAsync(http, factory, cursor, Wanted, ct);

                // Wait for a new event, until the next heartbeat at most.
                var untilBeat = lastBeat + heartbeat - DateTimeOffset.UtcNow;
                if (untilBeat > TimeSpan.Zero && await subscription.WaitAsync(untilBeat, ct))
                    continue;

                // A heartbeat (an SSE comment): without messages, a proxy / NAT in between will not cut the connection
                // as idle, and the subscriber can tell that it is still alive.
                // It also checks that the key has not been revoked; a long connection is otherwise only checked when it
                // connects.
                if (apiKeyId is { } id && !await keys.IsActiveAsync(id, ct))
                    return;
                await http.Response.WriteAsync(": ping\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                lastBeat = DateTimeOffset.UtcNow;
            }
        })
        .RequireAuthorization(GatewayRoles.Api)
        .WithSummary("SSE stream of live events")
        .WithDescription(
            "Stay connected to receive new events as they happen (like Slack Socket Mode). `chats` filters by chat, comma-separated; omit it for all. "
            + "The SSE `id` is the event sequence number: reconnect with `Last-Event-ID` (the last `id` received) to replay what was published while disconnected; "
            + "without one, pass `afterMessage` (the last Teams message id handled) to resume after that message. "
            + "Sends a `: ping` heartbeat while idle; the stream closes if the API key is revoked.")
        .WithTags("Events");
    }

    /// <summary>
    /// The number after which to start sending:
    /// 1. a valid <c>Last-Event-ID</c> (a reconnect);
    /// 2. without one, <paramref name="afterMessage"/>: a subscriber that restarted and did not keep the number, but
    ///    knows the last message it passed on (the relay reads it back from Slack, for example) → catches up from after
    ///    that message was first published (later edits are sent again too; subscribers remove duplicates by version).
    ///    A message outside <paramref name="chats"/> (null = no limit) counts as not there: how much is caught up would
    ///    reveal whether another chat has it;
    /// 3. neither / not understood / higher than the highest number so far (such as a message id given as the number) →
    ///    starts from now, without catching up.
    /// </summary>
    internal static async Task<long> StartCursorAsync(
        IDbContextFactory<GatewayDbContext> factory, string? lastEventId, string? afterMessage, IReadOnlyCollection<string>? chats, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var max = await db.PublishedEvents.MaxAsync(e => (long?)e.Seq, ct) ?? 0;
        if (long.TryParse(lastEventId, out var last) && last >= 0 && last <= max)
            return last;
        if (string.IsNullOrEmpty(afterMessage))
            return max;
        var published = db.PublishedEvents.Where(e => e.MessageId == afterMessage);
        if (chats is not null)
            published = published.Where(e => chats.Contains(e.ConversationId));
        return await published.MinAsync(e => (long?)e.Seq, ct) ?? max;
    }

    /// <summary>
    /// Sends the stored events after <paramref name="cursor"/> in batches, and returns the new cursor (events of
    /// unwanted chats count as processed).
    /// </summary>
    private static async Task<long> ReplayAsync(
        HttpContext http, IDbContextFactory<GatewayDbContext> factory, long cursor, Func<string, bool> wanted, CancellationToken ct)
    {
        while (true)
        {
            var batch = await EventLog.ReadAfterAsync(factory, cursor, ReplayBatch, ct);
            foreach (var evt in batch)
            {
                if (wanted(evt.ConversationId))
                    await WriteAsync(http, evt.Seq, evt.Kind, evt.Payload, ct);
                cursor = evt.Seq;
            }
            if (batch.Count < ReplayBatch)
                return cursor;
        }
    }

    private static async Task WriteAsync(HttpContext http, long seq, string kind, string json, CancellationToken ct)
    {
        await http.Response.WriteAsync($"id: {seq}\nevent: {kind}\ndata: {json}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
