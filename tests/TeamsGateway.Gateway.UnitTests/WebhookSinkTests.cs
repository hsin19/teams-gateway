using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>Webhook sink (ADR 0006): each has its own cursor, delivers in order, moves on only after success, resends the same event after a failure, and is disabled when too far behind.</summary>
public class WebhookSinkTests
{
    private const string Conv = "19:x@thread.v2";
    private readonly WebhookSecretProtector _secrets = new(new EphemeralDataProtectionProvider());

    [Fact]
    public async Task Revoked_key_and_inactive_webhooks_are_not_delivered()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        var keys = new ApiKeyService(db);
        var (kept, _) = await keys.CreateAsync("kept", ct: ct);
        var (revoked, _) = await keys.CreateAsync("revoked", ct: ct);
        await using (var ctx = db.CreateDbContext())
        {
            ctx.WebhookSubscriptions.AddRange(
                Hook(kept.Id, "https://kept.example/all"),
                Hook(kept.Id, "https://kept.example/inactive", active: false),
                Hook(revoked.Id, "https://revoked.example/all"));
            await ctx.SaveChangesAsync(ct);
        }
        await keys.RevokeAsync(revoked.Id, ct);

        var hooks = await WebhookSink.ActiveHooksAsync(db, ct);

        Assert.Equal(["https://kept.example/all"], hooks.Select(h => h.TargetUrl));
    }

    // Delivers in order, with the event's sequence number and the format version in headers and the body signed with HMAC; the cursor only moves after a successful delivery
    [Fact]
    public async Task Delivers_pending_events_in_order_and_advances_the_cursor()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        var hook = await AddHookAsync(db, secret: "s3cret");
        await PublishAsync(db, "100", "200");
        var target = new RecordingTarget();

        Assert.True(await Sink(db, target).DrainAsync(hook, ct));

        Assert.Equal(["1", "2"], target.Requests.Select(r => r.Seq));
        var first = target.Requests[0];
        Assert.Equal((EventKinds.Message, "1"), (first.Kind, first.SchemaVersion));
        Assert.Equal("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData("s3cret"u8.ToArray(), Encoding.UTF8.GetBytes(first.Body))), first.Signature);
        Assert.Equal(2, await CursorAsync(db, hook.Id));
    }

    // The target is down: stay at that event, don't skip it; the next time starts with the same one
    [Fact]
    public async Task Failed_delivery_keeps_the_cursor_and_retries_the_same_event()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        var hook = await AddHookAsync(db);
        await PublishAsync(db, "100", "200");
        var target = new RecordingTarget { FailFirst = 2 }; // fails twice before the first event succeeds

        Assert.False(await Sink(db, target).DrainAsync(hook, ct));
        Assert.Equal(0, await CursorAsync(db, hook.Id));

        Assert.False(await Sink(db, target).DrainAsync(await ReloadAsync(db, hook.Id), ct));
        Assert.True(await Sink(db, target).DrainAsync(await ReloadAsync(db, hook.Id), ct));

        Assert.Equal(["1", "1", "1", "2"], target.Requests.Select(r => r.Seq));
        Assert.Equal(2, await CursorAsync(db, hook.Id));
    }

    // A timeout also throws OperationCanceledException, but it isn't us stopping: count it as a failed delivery, don't let it stop the whole sink
    [Fact]
    public async Task Timeout_counts_as_a_failed_delivery()
    {
        using var db = new TestDb();
        var hook = await AddHookAsync(db);
        await PublishAsync(db, "100");
        var sink = new WebhookSink(new GatewayEventBus(), db, new SingleClientFactory(new TimingOutTarget()), _secrets,
            Options.Create(new GatewayOptions()), NullLogger<WebhookSink>.Instance);

        Assert.False(await sink.DrainAsync(hook, TestContext.Current.CancellationToken));

        Assert.Equal(0, await CursorAsync(db, hook.Id));
    }

    // Subscribed to one chat only: events of other chats aren't sent, but the cursor still moves (or the pruner could never clean up)
    [Fact]
    public async Task Other_conversations_are_skipped_but_the_cursor_moves_on()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        var hook = await AddHookAsync(db, conversationId: "19:other@thread.v2");
        await PublishAsync(db, "100");
        var target = new RecordingTarget();

        Assert.True(await Sink(db, target).DrainAsync(hook, ct));

        Assert.Empty(target.Requests);
        Assert.Equal(1, await CursorAsync(db, hook.Id));
    }

    // Still undeliverable after falling further behind than the retention days: disable it, so it can't make the event log grow forever
    [Fact]
    public async Task Webhook_lagging_beyond_retention_is_deactivated()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        var hook = await AddHookAsync(db);
        await using (var ctx = db.CreateDbContext())
        {
            ctx.PublishedEvents.Add(new PublishedEvent
            {
                MessageId = "100", ConversationId = Conv, Payload = "{}", SchemaVersion = 1,
                PublishedAt = DateTimeOffset.UtcNow.AddDays(-8),
            });
            await ctx.SaveChangesAsync(ct);
        }

        Assert.False(await Sink(db, new RecordingTarget { FailFirst = 1 }).DrainAsync(hook, ct));

        Assert.False((await ReloadAsync(db, hook.Id)).Active);
    }

    // The pruner only removes events that every sink has delivered and that are past the retention days; with no webhook waiting, only the age counts
    [Fact]
    public async Task Pruner_keeps_old_events_a_webhook_has_not_received()
    {
        using var db = new TestDb();
        var ct = TestContext.Current.CancellationToken;
        await PublishAsync(db, "100", "200", "300");
        await using (var ctx = db.CreateDbContext())
            await ctx.PublishedEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.PublishedAt, DateTimeOffset.UtcNow.AddDays(-8)), ct);
        var hook = await AddHookAsync(db);
        await using (var ctx = db.CreateDbContext())
            await ctx.WebhookSubscriptions.ExecuteUpdateAsync(s => s.SetProperty(w => w.DeliveredSeq, 1L), ct); // only delivered up to 1
        var sink = Sink(db, new RecordingTarget());
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7);

        Assert.Equal(1, await PublishedEventPruner.PruneAsync(db, [sink], cutoff, ct));
        await using (var ctx = db.CreateDbContext())
            Assert.Equal([2L, 3L], ctx.PublishedEvents.OrderBy(e => e.Seq).Select(e => e.Seq));

        await using (var ctx = db.CreateDbContext())
            await ctx.WebhookSubscriptions.Where(w => w.Id == hook.Id).ExecuteDeleteAsync(ct);
        Assert.Equal(2, await PublishedEventPruner.PruneAsync(db, [sink], cutoff, ct));
    }

    // One target is slow (not failed or timed out yet): other webhooks still get new events right away, without waiting for it to finish its round
    [Fact]
    public async Task Slow_webhook_does_not_hold_up_the_others()
    {
        using var db = TestDb.OnDisk(); // webhooks deliver at the same time, so each needs its own DB connection
        var ct = TestContext.Current.CancellationToken;
        var bus = new GatewayEventBus();
        await AddHookAsync(db, url: "https://slow.example/in");
        await AddHookAsync(db, url: "https://fast.example/in");
        var target = new GatedTarget(slowHost: "slow.example");
        var sink = new WebhookSink(bus, db, new SingleClientFactory(target), _secrets,
            Options.Create(new GatewayOptions { EventRetentionDays = 7 }), NullLogger<WebhookSink>.Instance);
        await sink.StartAsync(ct);
        try
        {
            await PublishAsync(db, bus, "100");
            Assert.Equal("1", await target.NextFastAsync(ct)); // the slow one is stuck at the first event

            await PublishAsync(db, bus, "200");
            Assert.Equal("2", await target.NextFastAsync(ct));
        }
        finally
        {
            target.Release();
            await sink.StopAsync(CancellationToken.None);
        }
    }

    private WebhookSink Sink(TestDb db, RecordingTarget target) =>
        new(new GatewayEventBus(), db, new SingleClientFactory(target), _secrets,
            Options.Create(new GatewayOptions { EventRetentionDays = 7 }), NullLogger<WebhookSink>.Instance);

    private async Task<WebhookSubscription> AddHookAsync(TestDb db, string? conversationId = null, string? secret = null, string url = "https://hook.example/in")
    {
        var ct = TestContext.Current.CancellationToken;
        var (key, _) = await new ApiKeyService(db).CreateAsync("hook", ct: ct);
        var hook = Hook(key.Id, url, conversationId);
        hook.Secret = _secrets.Protect(secret);
        await using var ctx = db.CreateDbContext();
        ctx.WebhookSubscriptions.Add(hook);
        await ctx.SaveChangesAsync(ct);
        return hook;
    }

    private static Task PublishAsync(TestDb db, params string[] messageIds) => PublishAsync(db, new GatewayEventBus(), messageIds);

    private static async Task PublishAsync(TestDb db, GatewayEventBus bus, params string[] messageIds)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var ctx = db.CreateDbContext())
        {
            if (!await ctx.Conversations.AnyAsync(ct))
            {
                ctx.Conversations.Add(new Conversation { Id = Conv, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
                await ctx.SaveChangesAsync(ct);
            }
        }
        var ingestor = new MessageIngestor(db, bus);
        foreach (var id in messageIds)
            await ingestor.UpsertAsync(new MessageDto(id, Conv, "8:me", "me", "Text", "hi", 1, DateTimeOffset.UtcNow, long.Parse(id)), "{}", publish: true, ct);
    }

    private static async Task<long> CursorAsync(TestDb db, Guid hookId) => (await ReloadAsync(db, hookId)).DeliveredSeq;

    private static async Task<WebhookSubscription> ReloadAsync(TestDb db, Guid hookId)
    {
        await using var ctx = db.CreateDbContext();
        return await ctx.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == hookId, TestContext.Current.CancellationToken);
    }

    private static WebhookSubscription Hook(Guid apiKeyId, string url, string? conversationId = null, bool active = true) => new()
    {
        Id = Guid.NewGuid(),
        ApiKeyId = apiKeyId,
        ConversationId = conversationId,
        TargetUrl = url,
        Active = active,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Fake webhook target: records each request; returns 503 until <see cref="FailFirst"/> requests have come in.</summary>
    private sealed class RecordingTarget : HttpMessageHandler
    {
        public int FailFirst { get; init; }

        public List<(string Seq, string Kind, string SchemaVersion, string? Signature, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string Header(string name) => request.Headers.TryGetValues(name, out var v) ? v.Single() : "";
            Requests.Add((Header("X-TeamsGateway-Seq"), Header("X-TeamsGateway-Event"), Header("X-TeamsGateway-Schema-Version"),
                request.Headers.TryGetValues("X-TeamsGateway-Signature", out var sig) ? sig.Single() : null,
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(Requests.Count <= FailFirst ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        }
    }

    /// <summary>Requests to <paramref name="slowHost"/> stop and wait for <see cref="Release"/>; others are taken and get 200, and the sequence numbers received can be read in order.</summary>
    private sealed class GatedTarget(string slowHost) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Threading.Channels.Channel<string> _fast = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public void Release() => _release.TrySetResult();

        /// <summary>The next event sequence number the fast one receives; fails after 5 seconds without one.</summary>
        public async Task<string> NextFastAsync(CancellationToken ct)
        {
            try
            {
                return await _fast.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (TimeoutException)
            {
                Assert.Fail("The fast webhook got nothing within 5s: it is waiting on the slow one");
                throw;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == slowHost)
                await _release.Task.WaitAsync(cancellationToken);
            else
                await _fast.Writer.WriteAsync(request.Headers.GetValues("X-TeamsGateway-Seq").Single(), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class TimingOutTarget : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
