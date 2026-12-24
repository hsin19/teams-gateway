using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>回補、輪詢、慢更新整條跑一遍，chatsvc 是假的（<see cref="FakeChatsvc"/>）。</summary>
public sealed class SyncServicesTests : IDisposable
{
    private const string Broken = "19:a-broken@thread.v2"; // 排在前面
    private const string Conv = "19:b@thread.v2";

    private readonly TestDb _db = new();
    private readonly FakeChatsvc _chatsvc = new();
    private readonly ServiceProvider _services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SyncServicesTests()
    {
        var services = new ServiceCollection();
        services.AddMetrics().AddLogging();
        services.AddSingleton<IDbContextFactory<GatewayDbContext>>(_db);
        services.AddSingleton(new SkypeTokenProvider(new SecureStore(_db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance)
        {
            Current = new SkypeToken("token", "live:me", DateTimeOffset.UtcNow.AddHours(8)),
        });
        services.AddSingleton(sp => new ChatsvcClient(
            new HttpClient(_chatsvc) { BaseAddress = new Uri("https://chatsvc.test/v1/users/ME/") }, sp.GetRequiredService<SkypeTokenProvider>(), NullLogger<ChatsvcClient>.Instance));
        services.AddSingleton<GatewayEventBus>();
        services.AddSingleton(sp => new MessageIngestor(_db, sp.GetRequiredService<GatewayEventBus>()));
        services.AddSingleton<GatewayMetrics>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Backfiller>(sp));
        _services = services.BuildServiceProvider();
    }

    // chatsvc 給的是新→舊：照原樣發出去，訂閱者那邊（Slack）順序會顛倒
    [Theory]
    [InlineData("backfill")]
    [InlineData("poll")]
    [InlineData("reconcile")]
    public async Task Missed_messages_are_published_oldest_first(string service)
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 1), Message(minutesAgo: 2), Message(minutesAgo: 3)];

        await RunAsync(service);

        Assert.Equal(_chatsvc.Messages[Conv].Select(m => m.Id).Reverse(), await PublishedAsync());
    }

    // 帳號被踢出某個群（403）：排在它後面的對話照樣要輪到
    [Theory]
    [InlineData("poll")]
    [InlineData("reconcile")]
    public async Task One_failing_chat_does_not_stop_the_others(string service)
    {
        await AddConversationAsync(Broken, syncedMinutesAgo: 10);
        await AddConversationAsync(Conv, syncedMinutesAgo: 10);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 1)];

        await RunAsync(service);

        Assert.Single(await PublishedAsync());
    }

    // 取消訂閱的對話不再追（帳號所在的群不只訂閱的那些）
    [Theory]
    [InlineData("poll")]
    [InlineData("reconcile")]
    public async Task Unsubscribed_chats_are_not_followed(string service)
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10, subscribed: false);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 1)];

        await RunAsync(service);

        Assert.Empty(await PublishedAsync());
    }

    // Trouter 推的是帳號所有的對話：沒訂閱的不能入庫，更不能發給訂閱者
    [Fact]
    public async Task Pushes_from_unsubscribed_chats_are_dropped()
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10, subscribed: false);
        var trouter = new TrouterBackgroundService(null!, _services.GetRequiredService<MessageIngestor>(), _services.GetRequiredService<GatewayMetrics>(), NullLogger<TrouterBackgroundService>.Instance);
        var message = new MessageDto("1792640000000", Conv, "8:bob", "Bob", "Text", "hi", 1, DateTimeOffset.UtcNow, 1792640000000);

        await trouter.OnMessageAsync(new IncomingMessage(message, null, "{}"), Ct);

        Assert.Empty(await PublishedAsync());
        await using var db = _db.CreateDbContext();
        Assert.Equal(0, await db.MessageEvents.CountAsync(Ct));
    }

    // 不支援的類型不能默默消失：訂閱中的對話要計數（加人之類也算，正在輸入不是訊息、不算），沒訂閱的不關 gateway 的事
    [Theory]
    [InlineData("RichText/Media_Card", true, 1)]
    [InlineData("ThreadActivity/AddMember", true, 1)]
    [InlineData("Control/Typing", true, 0)]
    [InlineData("RichText/Media_Card", false, 0)]
    public async Task Unsupported_types_are_counted_but_not_stored(string type, bool subscribed, int counted)
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10, subscribed: subscribed);
        var meters = _services.GetRequiredService<IMeterFactory>();
        var skipped = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Name == "teams_gateway.messages.skipped")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => skipped.Add((string?)tags[0].Value));
        listener.Start();
        var trouter = new TrouterBackgroundService(null!, _services.GetRequiredService<MessageIngestor>(), _services.GetRequiredService<GatewayMetrics>(), NullLogger<TrouterBackgroundService>.Instance);

        await trouter.OnMessageAsync(
            new IncomingMessage(new MessageDto("1792640000000", Conv, "8:bob", "Bob", type, "x", 1, DateTimeOffset.UtcNow, 1792640000000), null, "{}"), Ct);

        Assert.Equal(Enumerable.Repeat(type, counted), skipped);
        Assert.Empty(await PublishedAsync());
        await using var db = _db.CreateDbContext();
        Assert.Equal(0, await db.MessageEvents.CountAsync(Ct));
    }

    // 剛發的先留給 Trouter：輪詢搶先抓到的話，會誤報成 Trouter 漏接
    [Fact]
    public async Task Poll_leaves_fresh_messages_to_trouter()
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 0)];

        await RunAsync("poll");

        Assert.Empty(await PublishedAsync());
    }

    // 第一次訂閱補的是歷史，不是漏接：只存，不洗進訂閱者
    [Fact]
    public async Task First_backfill_stores_history_without_publishing()
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: null);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 1)];

        await RunAsync("backfill");

        Assert.Empty(await PublishedAsync());
        await using var db = _db.CreateDbContext();
        Assert.Equal(1, await db.MessageEvents.CountAsync(Ct));
    }

    // 抓滿上限 = 最舊那段可能沒抓到：水位線一動，那段就再也不會補
    [Theory]
    [InlineData("backfill")]
    [InlineData("poll")]
    public async Task Watermark_stays_when_the_page_limit_was_hit(string service)
    {
        var before = await AddConversationAsync(Conv, syncedMinutesAgo: 10);
        _chatsvc.Messages[Conv] = [Message(minutesAgo: 1), Message(minutesAgo: 2)];

        await RunAsync(service, maxMessages: 2);

        Assert.Equal(before, await SyncedThroughAsync());
    }

    // 剛發的訊息 chatsvc 歷史可能還讀不到：水位線要往回留一段，下次重疊抓
    [Fact]
    public async Task Backfill_watermark_leaves_time_for_new_messages_to_settle()
    {
        await AddConversationAsync(Conv, syncedMinutesAgo: 10);
        _chatsvc.Messages[Conv] = [];
        var before = DateTimeOffset.UtcNow;

        await RunAsync("backfill");

        Assert.InRange((await SyncedThroughAsync())!.Value, before.AddMinutes(-1), DateTimeOffset.UtcNow - Backfiller.SettleTime);
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private Task RunAsync(string service, int maxMessages = 100)
    {
        var options = Options.Create(new GatewayOptions());
        return service switch
        {
            "backfill" => new Backfiller(_services.GetRequiredService<ChatsvcClient>(), _services.GetRequiredService<MessageIngestor>(),
                _services.GetRequiredService<GatewayMetrics>(), _db, options, NullLogger<Backfiller>.Instance)
            { MaxMessages = maxMessages }
                .BackfillAsync(Conv, publishGap: true, Ct),
            "poll" => new PollService(_services, options, NullLogger<PollService>.Instance) { MaxMessages = maxMessages }.PollAllAsync(Ct),
            "reconcile" => new ReconcileService(_services, options, NullLogger<ReconcileService>.Instance).ReconcileAllAsync(Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(service)),
        };
    }

    private async Task<DateTimeOffset?> AddConversationAsync(string id, int? syncedMinutesAgo, bool subscribed = true)
    {
        // DB 只存到毫秒
        DateTimeOffset? synced = syncedMinutesAgo is { } m
            ? DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-m).ToUnixTimeMilliseconds())
            : null;
        await using var db = _db.CreateDbContext();
        db.Conversations.Add(new Conversation { Id = id, Subscribed = subscribed, SyncedThrough = synced, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return synced;
    }

    private async Task<DateTimeOffset?> SyncedThroughAsync()
    {
        await using var db = _db.CreateDbContext();
        return (await db.Conversations.SingleAsync(c => c.Id == Conv, Ct)).SyncedThrough;
    }

    private async Task<IEnumerable<string>> PublishedAsync() => (await EventLog.ReadAfterAsync(_db, 0, limit: 500, Ct)).Select(e => e.MessageId);

    private static (string Id, DateTimeOffset Time) Message(int minutesAgo)
    {
        var time = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo);
        return ($"{time.ToUnixTimeMilliseconds()}", time);
    }

    /// <summary>照對話回訊息（新→舊，跟真的一樣）；沒設的對話回 403。</summary>
    private sealed class FakeChatsvc : HttpMessageHandler
    {
        public Dictionary<string, (string Id, DateTimeOffset Time)[]> Messages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (Messages.Where(m => path.Contains(m.Key, StringComparison.Ordinal)).Select(m => m.Value).FirstOrDefault() is not { } messages)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") });
            var body = JsonSerializer.Serialize(new
            {
                messages = messages.Select(m => new { id = m.Id, messagetype = "Text", content = "hi", imdisplayname = "Bob", composetime = m.Time.ToString("O") }),
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
