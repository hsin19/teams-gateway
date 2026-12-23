using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// 單則轉送失敗：Slack 不通就等到恢復，重試也不會好的才放棄這則；不管哪種都不能把例外丟給外層（會被當成 SSE 斷線、訊息默默消失）。
/// </summary>
public class RelayRetryTests
{
    private const string Conv = "19:x@thread.v2";
    private static readonly Dictionary<string, string> Routes = new() { [Conv] = "C1" };
    private static readonly MessageDto Message = new("1792640000000", Conv, "8:me", "Me", "Text", "hi", 1, DateTimeOffset.UtcNow, 1792640000000);

    [Fact]
    public async Task Transient_slack_failure_is_retried()
    {
        var slack = new FlakySlack(failures: 1);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    [Fact]
    public async Task Persistent_failure_gives_up_without_throwing()
    {
        var slack = new ScriptedSlack((HttpStatusCode.OK, "not json"));
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(3, slack.Posts); // 第一次 + 兩次重試
        Assert.Null(links.Lookup(Message.Id));
    }

    // 放棄的那則重啟續接也補不回來（續接點是 Slack 上最新那則），所以 Slack 斷多久就等多久
    [Fact]
    public async Task Message_survives_an_outage_longer_than_the_retry_delays()
    {
        var slack = new FlakySlack(failures: 20);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // Slack 掛掉時前面的 proxy 回 5xx + HTML，跟連不上一樣要等
    [Fact]
    public async Task Server_error_without_a_json_body_counts_as_an_outage()
    {
        var html = (HttpStatusCode.ServiceUnavailable, "<html>down</html>");
        var slack = new ScriptedSlack(html, html, html, html, html, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // 可能是這一則的內容讓 Slack 出錯：一直等會卡住後面所有對話
    [Fact]
    public async Task Error_reported_by_slack_gives_up_once_patience_runs_out()
    {
        var slack = new ScriptedSlack(Error("internal_error"));
        var (worker, links) = Worker(slack, slackErrorPatience: TimeSpan.Zero);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(3, slack.Posts);
        Assert.Null(links.Lookup(Message.Id));
    }

    [Fact]
    public async Task Error_reported_by_slack_is_retried_beyond_the_retry_delays()
    {
        var error = Error("internal_error");
        var slack = new ScriptedSlack(error, error, error, error, error, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // 逾時不代表沒貼成：重試不限次數，不先看頻道的話每次逾時都可能多一則
    [Fact]
    public async Task Post_that_succeeded_despite_a_timeout_is_not_posted_again()
    {
        var slack = new TimesOutAfterPosting();
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(1, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
        Assert.Equal(Message.Version, links.Lookup(Message.Id)?.Version);
    }

    // 編輯：留證貼成了、原地更新一直失敗，重試時不能每次都再留一則
    [Fact]
    public async Task Failing_edit_archives_the_old_version_once()
    {
        var down = (HttpStatusCode.ServiceUnavailable, "");
        var slack = new ScriptedSlack(Ok, down, down, down, down, Ok);
        var (worker, links) = Worker(slack);
        links.Remember(Message.Id, "C1", "111.222", "*Me*:\nhi", Message.Version);
        var edited = Message with { Content = "hi (edited)", Version = Message.Version + 1000, Edited = true };

        await worker.RelayWithRetryAsync(edited, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(["chat.postMessage", .. Enumerable.Repeat("chat.update", 5)], slack.Methods);
        Assert.Equal(edited.Version, links.Lookup(Message.Id)?.Version);
    }

    // 關掉 relay 時不能卡在等 Slack 恢復
    [Fact]
    public async Task Waiting_out_an_outage_stops_on_shutdown()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (worker, _) = Worker(new FlakySlack(failures: int.MaxValue), retryDelays: [TimeSpan.FromHours(1)]);

        var relaying = worker.RelayWithRetryAsync(Message, Routes, null, stopping.Token);
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relaying);
    }

    [Fact]
    public void Outage_delay_doubles_up_to_the_cap()
    {
        var (worker, _) = Worker(new FlakySlack(0), retryDelays: [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)]);

        Assert.Equal([2, 10, 20, 40, 60, 60], Enumerable.Range(0, 6).Select(n => worker.OutageDelay(n).TotalSeconds));
        Assert.Equal(60, worker.OutageDelay(100_000).TotalSeconds);
    }

    // Slack 限流不是丟例外，是 HTTP 429 + {"ok":false,"error":"ratelimited"}：一樣要重試，不然那則就掉了
    [Fact]
    public async Task Rate_limited_post_is_retried()
    {
        var slack = new ScriptedSlack(RateLimited, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // 429 的 body 不一定是 JSON：先看狀態碼，不能死在解析上、被當成一般錯誤耗掉重試次數
    [Fact]
    public async Task Rate_limit_without_a_json_body_does_not_use_up_retries()
    {
        var html = (HttpStatusCode.TooManyRequests, "<html>slow down</html>");
        var slack = new ScriptedSlack(html, html, html, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // 限流一定會過去：等多久照 Slack 說的，不算重試次數（一般錯誤只重試兩次，限流連來三次也要撐過去）
    [Fact]
    public async Task Rate_limit_does_not_use_up_retries()
    {
        var slack = new ScriptedSlack(RateLimited, RateLimited, RateLimited, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(4, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // Slack 自己出錯（ok:false + internal_error）是暫時的，跟網路錯誤一樣重試
    [Fact]
    public async Task Slack_internal_error_is_retried()
    {
        var slack = new ScriptedSlack(Error("internal_error"), Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // 編輯：chat.update 被拒時 Slack 上還是舊版，對照表不能記成新版（不然之後就以為已經更新過了）
    [Fact]
    public async Task Failed_edit_keeps_the_shown_version()
    {
        // 留證的 thread 回覆成功，原地更新被拒
        var slack = new ScriptedSlack(Ok, Error("cant_update_message"));
        var (worker, links) = Worker(slack);
        links.Remember(Message.Id, "C1", "111.222", "*Me*:\nhi", Message.Version);
        var edited = Message with { Content = "hi (edited)", Version = Message.Version + 1000, Edited = true };

        await worker.RelayWithRetryAsync(edited, Routes, null, TestContext.Current.CancellationToken);

        var shown = links.Lookup(Message.Id);
        Assert.Equal(Message.Version, shown?.Version);
        Assert.Equal("*Me*:\nhi", shown?.Text);
    }

    private static readonly (HttpStatusCode Status, string Body) Ok = (HttpStatusCode.OK, """{"ok":true,"ts":"111.222"}""");
    private static readonly (HttpStatusCode Status, string Body) RateLimited = (HttpStatusCode.TooManyRequests, """{"ok":false,"error":"ratelimited"}""");

    private static (HttpStatusCode Status, string Body) Error(string error) => (HttpStatusCode.OK, $$"""{"ok":false,"error":"{{error}}"}""");

    private static (RelayWorker Worker, MessageLinks Links) Worker(
        HttpMessageHandler slackHandler, TimeSpan? slackErrorPatience = null, TimeSpan[]? retryDelays = null)
    {
        var links = new MessageLinks();
        var unused = new HttpClient(new FlakySlack(int.MaxValue)) { BaseAddress = new Uri("http://localhost") };
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(unused, NullLogger<GatewayEventStream>.Instance), links, NullLogger<SseEventSource>.Instance),
            new SlackClient(new HttpClient(slackHandler) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance),
            new GatewayMediaClient(unused, NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slackHandler, links),
            RelayFakes.Bot(slackHandler),
            RelayFakes.Account(),
            Options.Create(new RelayOptions()),
            NullLogger<RelayWorker>.Instance)
        {
            RetryDelays = retryDelays ?? [TimeSpan.Zero, TimeSpan.Zero],
            SlackErrorPatience = slackErrorPatience ?? TimeSpan.FromMinutes(10),
        };
        return (worker, links);
    }

    /// <summary>重試前查頻道用的 method 的回應；不是那幾個回 null。<paramref name="posted"/> 是頻道裡已經有的那則 Teams 訊息。</summary>
    private static HttpResponseMessage? Lookup(string method, MessageDto? posted)
    {
        var body = method switch
        {
            "auth.test" => """{"ok":true,"user_id":"UBOT","bot_id":"BBOT"}""",
            "conversations.history" => JsonSerializer.Serialize(new { ok = true, messages = posted is null ? [] : new[] { Relayed(posted) } }),
            _ => null,
        };
        return body is null ? null : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static object Relayed(MessageDto message) => new
    {
        ts = "111.222",
        bot_id = "BBOT",
        text = "hi",
        metadata = new
        {
            event_type = "teams_relay",
            event_payload = new { teams_id = message.Id, version = message.Version, chat = message.ConversationId },
        },
    };

    /// <summary>第一次貼成了、但回應沒等到（逾時）；再貼就是第二則。</summary>
    private sealed class TimesOutAfterPosting : HttpMessageHandler
    {
        public int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Lookup(request.RequestUri!.Segments[^1], Posts > 0 ? Message : null) is { } lookup)
                return Task.FromResult(lookup);
            if (++Posts == 1)
                throw new TaskCanceledException("The request timed out", new TimeoutException());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"ts":"111.333"}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// 貼、改訊息時照順序回給定的回應（429 時帶 <c>Retry-After: 0</c>，測試不用真的等），用完就一直回最後一個；
    /// 重試前查頻道用的 <c>auth.test</c>、<c>conversations.history</c> 一律成功、頻道是空的。
    /// </summary>
    private sealed class ScriptedSlack(params (HttpStatusCode Status, string Body)[] script) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        public int Posts => Methods.Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var method = request.RequestUri!.Segments[^1];
            if (Lookup(method, posted: null) is { } lookup)
                return Task.FromResult(lookup);
            var (status, body) = script[Math.Min(Methods.Count, script.Length - 1)];
            Methods.Add(method);
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (status == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new(TimeSpan.Zero);
            return Task.FromResult(response);
        }
    }

    /// <summary>前 <paramref name="failures"/> 次丟網路錯誤，之後回 Slack 成功。</summary>
    private sealed class FlakySlack(int failures) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Calls <= failures)
                throw new HttpRequestException("Slack is temporarily unreachable");
            if (Lookup(request.RequestUri!.Segments[^1], posted: null) is { } lookup)
                return Task.FromResult(lookup);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"ts":"111.222"}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}
