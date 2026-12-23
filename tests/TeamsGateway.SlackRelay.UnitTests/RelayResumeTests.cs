using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// relay 重啟後的續接點 = Slack 上最新一則轉過去的 Teams 訊息。只看近期歷史的話，
/// 近期沒轉過東西時續接點會退回「現在」，停機期間 gateway 發出的事件就漏了。
/// </summary>
public class RelayResumeTests
{
    private const string Relayed = """
        {"ok":true,"messages":[{"ts":"1792000000.000100","text":"*Bob*:\nhi","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
        """;
    private const string Empty = """{"ok":true,"messages":[]}""";

    // 近 24 小時沒轉過東西（安靜的對話、週末、Slack 剛清過）：往更早的歷史找最新一則當續接點
    [Fact]
    public async Task Resume_point_comes_from_older_history_when_nothing_was_relayed_recently()
    {
        var (worker, links, slack) = Worker();
        slack.Respond = uri => !uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) ? null
            : uri.Query.Contains("oldest=", StringComparison.Ordinal) ? Empty : Relayed;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Equal("T1", links.NewestTeamsId());
    }

    // 近期就找得到：不用再往前翻
    [Fact]
    public async Task Recent_history_needs_no_older_lookup()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["conversations.history"] = Relayed;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Equal("T1", links.NewestTeamsId());
        Assert.Single(slack.Requests, r => r.Method == "conversations.history");
    }

    // 頻道裡從來沒轉過（第一次啟動）：沒有續接點，從現在開始
    [Fact]
    public async Task No_relayed_message_at_all_leaves_no_resume_point()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["conversations.history"] = Empty;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Null(links.NewestTeamsId());
    }

    // 從 Slack 回覆時要知道送去哪個對話：一個頻道可能對到多個對話，所以對話 id 跟 Teams id 一起夾在 metadata 裡
    [Fact]
    public async Task Relayed_message_metadata_carries_the_chat()
    {
        var (worker, _, slack) = Worker();
        var message = new MessageDto("1792640000000", "19:x@thread.v2", "8:bob", "Bob", "Text", "hi", 1, DateTimeOffset.UtcNow, 1792640000000);

        await worker.RelayWithRetryAsync(message, Routes, null, TestContext.Current.CancellationToken);

        var post = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal("19:x@thread.v2", post.Body.GetProperty("metadata").GetProperty("event_payload").GetProperty("chat").GetString());
    }

    // 重啟回補時連對話一起記回來；metadata 缺版本或對話的不當成轉過的訊息
    [Fact]
    public async Task Warmup_remembers_the_chat_and_skips_incomplete_metadata()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["conversations.history"] = """
            {"ok":true,"messages":[
              {"ts":"1792000000.000300","text":"*Bob*:\nnew","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T3","version":3,"chat":"19:x@thread.v2"}}},
              {"ts":"1792000000.000200","text":"*Bob*:\nno chat","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T2","version":2}}},
              {"ts":"1792000000.000100","text":"*Bob*:\nno version","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","chat":"19:x@thread.v2"}}}]}
            """;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Equal("19:x@thread.v2", links.Lookup("T3")?.Chat);
        Assert.Null(links.Lookup("T2"));
        Assert.Null(links.Lookup("T1"));
    }

    // 同一個頻道裡別的 bot（例如本機開發用的另一個）也夾著 teams_relay metadata：只認自己 bot 貼的，續接點才不會跳到別人的進度
    [Fact]
    public async Task Warmup_ignores_relay_metadata_from_another_bot()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";
        slack.Responses["conversations.history"] = """
            {"ok":true,"messages":[
              {"ts":"1792000000.000300","bot_id":"BOTHER","text":"*Bob*:\nother","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T3","version":3,"chat":"19:x@thread.v2"}}},
              {"ts":"1792000000.000100","bot_id":"BME","text":"*Bob*:\nmine","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
            """;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Null(links.Lookup("T3"));
        Assert.Equal("T1", links.NewestTeamsId());
    }

    // 重啟時 auth.test 一時失敗：等查到自己是哪個 bot 才回補，不能先不過濾（會把別的 bot 轉的當成自己的、續接點跑掉）
    [Fact]
    public async Task Warmup_waits_for_the_bot_identity_instead_of_reading_unfiltered()
    {
        var (worker, links, slack) = Worker();
        var failures = 1;
        slack.RespondToBody = (method, _) => method == "auth.test" && failures-- > 0 ? """{"ok":false,"error":"internal_error"}""" : null;
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";
        slack.Responses["conversations.history"] = """
            {"ok":true,"messages":[
              {"ts":"1792000000.000300","bot_id":"BOTHER","text":"*Bob*:\nother","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T3","version":3,"chat":"19:x@thread.v2"}}},
              {"ts":"1792000000.000100","bot_id":"BME","text":"*Bob*:\nmine","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
            """;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Null(links.Lookup("T3"));
        Assert.Equal("T1", links.NewestTeamsId());
    }

    // 來源剛啟動時靠回補的對應決定從哪則續接：先讀的話就會漏掉停機那段
    [Fact]
    public async Task Events_are_read_only_after_the_warmup()
    {
        var slack = new RecordingSlack { BeforeRespondAsync = (_, _, ct) => Task.Delay(50, ct) };
        slack.Responses["conversations.history"] = """
            {"ok":true,"messages":[{"ts":"1792000000.000100","text":"*Bob*:\nhi","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
            """;
        var links = new MessageLinks();
        var source = new ResumePointSource(links);
        var worker = new RelayWorker(source, RelayFakes.Slack(slack), new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links, RelayFakes.Sends(slack, links), RelayFakes.Bot(slack), RelayFakes.Account(),
            Options.Create(new RelayOptions { Slack = { BotToken = "xoxb-1", DefaultChannel = "C1" } }), NullLogger<RelayWorker>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("T1", source.ResumedAfter);
    }

    /// <summary>沒有事件的來源：記下開始讀的那一刻會從哪則續接。</summary>
    private sealed class ResumePointSource(MessageLinks links) : IEventSource
    {
        public string? ResumedAfter { get; private set; }

        public bool Connected => true;

        public async IAsyncEnumerable<StreamEvent> ReadAsync(IReadOnlyCollection<string>? chats, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ResumedAfter = links.NewestTeamsId();
            await Task.CompletedTask;
            yield break;
        }
    }

    private static Dictionary<string, string> Routes => new() { ["19:x@thread.v2"] = "C1" };

    private static (RelayWorker Worker, MessageLinks Links, RecordingSlack Slack) Worker()
    {
        var slack = new RecordingSlack();
        var links = new MessageLinks();
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), new MessageLinks(), NullLogger<SseEventSource>.Instance),
            new SlackClient(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slack, links),
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(new RelayOptions()),
            NullLogger<RelayWorker>.Instance);
        return (worker, links, slack);
    }
}
