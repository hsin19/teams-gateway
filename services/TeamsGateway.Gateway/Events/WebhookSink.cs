using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// The webhook sink (ADR 0006): each webhook has its own cursor (<see cref="WebhookSubscription.DeliveredSeq"/>). It
/// reads the internal log on from it, POSTs in order, and moves it only on success; on failure it backs off and sends
/// the same event again, without skipping (at least once; the receiver removes duplicates by
/// <c>X-TeamsGateway-Seq</c>). A target that is down only holds up itself.
/// Further behind than <c>EventRetentionDays</c>, it is disabled: a dead target must not make the event log grow
/// without end.
/// </summary>
public sealed class WebhookSink(
    GatewayEventBus bus,
    IDbContextFactory<GatewayDbContext> factory,
    IHttpClientFactory httpFactory,
    WebhookSecretProtector secrets,
    IOptions<GatewayOptions> options,
    ILogger<WebhookSink> logger) : BackgroundService, IEventSink
{
    public const string SinkName = "Webhook";

    /// <summary>
    /// The named HttpClient for deliveries (it checks the target's IP when connecting, see
    /// <see cref="WebhookTargetGuard"/>).
    /// </summary>
    public const string HttpClientName = "webhook";

    private const int Batch = 100;
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    // Wakes up regularly without new events too: for retries that are due and webhooks just registered.
    private static readonly TimeSpan IdleWake = TimeSpan.FromMinutes(1);

    // webhook id → the time of the next retry and the current backoff; only read and written in the delivery loop.
    private readonly Dictionary<Guid, (DateTimeOffset At, TimeSpan Backoff)> _retry = [];

    // webhook id → the run in progress (until it is up to date or fails); only read and written in the delivery loop.
    private readonly Dictionary<Guid, Task<bool>> _inFlight = [];

    public string Name => SinkName;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = bus.Subscribe();
        Task<bool>? notified = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Webhook dispatch failed");
            }

            // Dispatch again on a new event, when a run ends (it may have more to send, or a retry to schedule), or
            // when a retry is due.
            notified ??= subscription.WaitAsync(Timeout.InfiniteTimeSpan, stoppingToken);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var wake = Task.Delay(NextWake(), timer.Token);
            var woke = await Task.WhenAny([notified, wake, .. _inFlight.Values]);
            await timer.CancelAsync();
            if (woke == notified)
                notified = null;
        }

        // Shutting down: stoppingToken has canceled the runs in progress; wait for them to end, rather than leave them
        // touching the database in the background.
        await Task.WhenAll(_inFlight.Values.Cast<Task>()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async Task<long?> OldestPendingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var cursor = await db.WebhookSubscriptions
            .Where(w => w.Active && w.ApiKey!.RevokedAt == null)
            .MinAsync(w => (long?)w.DeliveredSeq, ct);
        return cursor + 1;
    }

    /// <summary>
    /// Collects the runs that ended (and schedules a retry for those that failed), then starts a run up to the newest
    /// event for every webhook that is neither sending nor backing off.
    /// It waits for none of them: a target that is slow (not failed, not timed out yet) only holds up itself, and the
    /// other webhooks still get new events right away.
    /// </summary>
    internal async Task DispatchAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, trip) in _inFlight.Where(t => t.Value.IsCompleted).ToList())
        {
            _inFlight.Remove(id);
            if (trip.IsFaulted)
                logger.LogError(trip.Exception, "Webhook {Id} delivery failed", id);
            if (trip.IsCompletedSuccessfully && trip.Result)
            {
                _retry.Remove(id);
                continue;
            }
            var backoff = _retry.TryGetValue(id, out var last)
                ? TimeSpan.FromTicks(Math.Min(last.Backoff.Ticks * 2, MaxBackoff.Ticks))
                : MinBackoff;
            _retry[id] = (now + backoff, backoff);
        }

        var hooks = await ActiveHooksAsync(factory, ct);
        foreach (var gone in _retry.Keys.Except(hooks.Select(h => h.Id)).ToList())
            _retry.Remove(gone); // deleted / disabled: no more retries

        // Only a webhook's own run moves its cursor, so read it again and start the next run only after that one ends.
        foreach (var hook in hooks)
            if (!_inFlight.ContainsKey(hook.Id) && (!_retry.TryGetValue(hook.Id, out var r) || r.At <= now))
                _inFlight[hook.Id] = DrainAsync(hook, ct);
    }

    /// <summary>
    /// Sends one webhook everything from its cursor to the newest: each success is recorded at once (not sent again
    /// after a restart), and events of other chats are skipped.
    /// On a failure it stops at that event and returns false; next time it starts with the same one.
    /// </summary>
    internal async Task<bool> DrainAsync(WebhookSubscription hook, CancellationToken ct)
    {
        var cursor = hook.DeliveredSeq;
        var saved = cursor;
        while (true)
        {
            var batch = await EventLog.ReadAfterAsync(factory, cursor, Batch, ct);
            foreach (var evt in batch)
            {
                if (hook.ConversationId is null || hook.ConversationId == evt.ConversationId)
                {
                    if (await PostAsync(hook, evt, ct) is { } error)
                    {
                        if (cursor != saved)
                            await SaveCursorAsync(hook.Id, cursor, ct);
                        await FailedAsync(hook, evt, error, ct);
                        return false;
                    }
                    await SaveCursorAsync(hook.Id, evt.Seq, ct);
                    saved = evt.Seq;
                }
                cursor = evt.Seq;
            }
            if (batch.Count < Batch)
            {
                if (cursor != saved)
                    await SaveCursorAsync(hook.Id, cursor, ct);
                return true;
            }
        }
    }

    /// <summary>
    /// The webhooks to deliver to: active, and the API key that registered them has not been revoked.
    /// </summary>
    internal static async Task<List<WebhookSubscription>> ActiveHooksAsync(IDbContextFactory<GatewayDbContext> factory, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.WebhookSubscriptions.Where(w => w.Active && w.ApiKey!.RevokedAt == null).AsNoTracking().ToListAsync(ct);
    }

    /// <summary>POSTs one event; returns null on success, and the reason on failure (for the log).</summary>
    private async Task<string?> PostAsync(WebhookSubscription hook, PublishedEvent evt, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(evt.Payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, hook.TargetUrl)
        {
            Content = new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } },
        };
        request.Headers.TryAddWithoutValidation("X-TeamsGateway-Event", evt.Kind); // message / reaction
        request.Headers.TryAddWithoutValidation("X-TeamsGateway-Seq", evt.Seq.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("X-TeamsGateway-Schema-Version", evt.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        if (secrets.Unprotect(hook.Secret) is { Length: > 0 } secret)
            request.Headers.TryAddWithoutValidation("X-TeamsGateway-Signature", "sha256=" + Sign(secret, body));

        try
        {
            using var response = await httpFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            return response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// It could not be delivered: disable the webhook when it is further behind than the retention days, otherwise log
    /// it and wait for the retry.
    /// </summary>
    private async Task FailedAsync(WebhookSubscription hook, PublishedEvent evt, string error, CancellationToken ct)
    {
        var retention = TimeSpan.FromDays(options.Value.EventRetentionDays);
        if (DateTimeOffset.UtcNow - evt.PublishedAt <= retention)
        {
            logger.LogWarning("Webhook {Id} failed to deliver event {Seq} ({Error}); will retry", hook.Id, evt.Seq, error);
            return;
        }
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.WebhookSubscriptions.Where(w => w.Id == hook.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.Active, false), ct);
        logger.LogWarning("Webhook {Id} ({Url}) is more than {Days} days behind and still failing ({Error}); deactivated it, register it again to resume",
            hook.Id, hook.TargetUrl, options.Value.EventRetentionDays, error);
    }

    private async Task SaveCursorAsync(Guid hookId, long seq, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.WebhookSubscriptions.Where(w => w.Id == hookId).ExecuteUpdateAsync(s => s.SetProperty(w => w.DeliveredSeq, seq), ct);
    }

    private TimeSpan NextWake()
    {
        if (_retry.Count == 0)
            return IdleWake;
        var wait = _retry.Values.Min(r => r.At) - DateTimeOffset.UtcNow;
        return wait <= TimeSpan.Zero ? TimeSpan.Zero : wait < IdleWake ? wait : IdleWake;
    }

    private static string Sign(string secret, byte[] body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
}
