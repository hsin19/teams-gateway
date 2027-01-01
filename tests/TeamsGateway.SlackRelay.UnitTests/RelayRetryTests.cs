using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// Relaying one message fails: if Slack can't be reached, wait until it is back; give the message up only when retrying can't help. Either way the exception must not reach the outer loop (it would be taken for an SSE disconnect, and the message would vanish silently).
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

        Assert.Equal(3, slack.Posts); // the first time + two retries
        Assert.Null(links.Lookup(Message.Id));
    }

    // A message given up can't be recovered by resuming after a restart either (the resume point is the newest one in Slack), so wait as long as Slack is down
    [Fact]
    public async Task Message_survives_an_outage_longer_than_the_retry_delays()
    {
        var slack = new FlakySlack(failures: 20);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // When Slack is down the proxy in front returns 5xx + HTML: wait, as when it can't be reached
    [Fact]
    public async Task Server_error_without_a_json_body_counts_as_an_outage()
    {
        var html = (HttpStatusCode.ServiceUnavailable, "<html>down</html>");
        var slack = new ScriptedSlack(html, html, html, html, html, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // Something in this very message may make Slack fail: waiting forever would block all the chats behind it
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

    // A timeout doesn't mean it wasn't posted: retries are unlimited, so without checking the channel first, every timeout could add another copy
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

    // When all of Slack is down, the calls that check the channel before a retry get the proxy's HTML too: they must not fail there and give the message up
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Message_survives_every_slack_endpoint_answering_with_html(HttpStatusCode status)
    {
        var calls = 0;
        var slack = new RememberingSlack { Fail = (_, _) => ++calls <= 12 ? Fault.Answer(status, "<html>down</html>") : null };
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Single(slack.Messages);
        Assert.NotNull(links.Lookup(Message.Id));
    }

    // Time spent waiting for the connection doesn't use up the patience for Slack's own errors, or one internal_error right after it is back would be enough to give up
    [Fact]
    public async Task One_error_right_after_an_outage_is_retried()
    {
        var slack = new RememberingSlack
        {
            Fail = (method, nth) => method != "chat.postMessage" ? null : nth <= 5 ? Fault.Unreachable : nth == 6 ? Fault.Error("internal_error") : null,
        };
        var (worker, links) = Worker(slack, slackErrorPatience: TimeSpan.Zero);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.NotNull(links.Lookup(Message.Id));
    }

    [Fact]
    public async Task Errors_reported_by_slack_stop_being_retried_after_the_patience()
    {
        var slack = new RememberingSlack { Fail = (method, _) => method == "chat.postMessage" ? Fault.Error("internal_error") : null };
        var (worker, links) = Worker(slack, slackErrorPatience: TimeSpan.FromMilliseconds(300));

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.True(slack.Calls["chat.postMessage"] > 3, "gave up before the patience ran out");
        Assert.Null(links.Lookup(Message.Id));
    }

    // "Can't find out" is not "not posted": taking it as not posted would post another copy
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "ratelimited")]
    [InlineData(HttpStatusCode.OK, "ratelimited")]
    [InlineData(HttpStatusCode.OK, "internal_error")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    public async Task Failed_lookup_after_a_timeout_does_not_post_again(HttpStatusCode status, string error)
    {
        var slack = new RememberingSlack
        {
            Fail = (method, nth) => (method, nth) switch
            {
                ("chat.postMessage", 1) => Fault.ResponseLost,
                ("conversations.history", 1) => Fault.Answer(status, $$"""{"ok":false,"error":"{{error}}"}"""),
                _ => null,
            },
        };
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Single(slack.Messages);
        Assert.Equal(slack.Messages[0].Ts, links.Lookup(Message.Id)?.Ts);
    }

    // Without permission to read history the app can never find out: a possible duplicate is better than not posting at all
    [Fact]
    public async Task Lookup_without_permission_does_not_block_the_message()
    {
        var slack = new RememberingSlack
        {
            Fail = (method, nth) => (method, nth) switch
            {
                ("chat.postMessage", 1) => Fault.Unreachable,
                ("conversations.history", _) => Fault.Error("missing_scope"),
                _ => null,
            },
        };
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.NotNull(links.Lookup(Message.Id));
    }

    [Fact]
    public async Task Reaction_note_is_not_posted_again_when_reading_the_thread_fails()
    {
        var slack = new RememberingSlack
        {
            Fail = (method, nth) => (method, nth) switch
            {
                ("chat.postMessage", 1) => Fault.ResponseLost,
                ("conversations.replies", 2) => Fault.Answer(HttpStatusCode.TooManyRequests, "<html>slow down</html>"),
                _ => null,
            },
        };
        var (worker, links) = Worker(slack);
        links.Remember(Message.Id, "C1", "111.222", "*Me*:\nhi", Message.Version);

        await worker.RelayReactionWithRetryAsync(
            new ReactionDto(Message.Id, Conv, "heart", "8:alice", "Alice", true, DateTimeOffset.UtcNow, 1), 42, TestContext.Current.CancellationToken);

        Assert.Single(slack.Messages);
        Assert.Equal(1, slack.Calls["reactions.add"]);
    }

    // Edit: the record in the thread was in fact posted, only its response never came
    [Fact]
    public async Task Archived_version_is_not_posted_again_after_a_timeout()
    {
        var slack = new RememberingSlack { Fail = (method, nth) => (method, nth) is ("chat.postMessage", 1) ? Fault.ResponseLost : null };
        var (worker, links) = Worker(slack);
        links.Remember(Message.Id, "C1", "111.222", "*Me*:\nhi", Message.Version);
        var edited = Message with { Content = "hi (edited)", Version = Message.Version + 1000, Edited = true };

        await worker.RelayWithRetryAsync(edited, Routes, null, TestContext.Current.CancellationToken);
        await worker.RelayWithRetryAsync(edited with { Version = edited.Version + 1000 }, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Messages.Count); // one per edit in the thread; the first one isn't repeated
        Assert.Equal(edited.Version + 1000, links.Lookup(Message.Id)?.Version);
    }

    // A message a person sent from Slack is edited in Teams for the second time: the link already has a version, and a retry after a timeout still has to check the thread first
    [Fact]
    public async Task Edit_note_on_a_human_message_is_not_posted_again_after_a_timeout()
    {
        var slack = new RememberingSlack { Fail = (method, nth) => (method, nth) is ("chat.postMessage", 1) ? Fault.ResponseLost : null };
        slack.Messages.Add(new("111.222", null, "<@UBOT> hi", default));
        var (worker, links) = Worker(slack);
        links.Remember(Message.Id, "C1", "111.222", "", Message.Version, chat: Conv, byBot: false);
        var edited = Message with { Content = "changed", Version = Message.Version + 1000, Edited = true };

        await worker.RelayWithRetryAsync(edited, Routes, null, TestContext.Current.CancellationToken);

        Assert.StartsWith("_Edited in Teams_", Assert.Single(slack.Messages, m => m.ThreadTs is not null).Text);
        Assert.Equal(edited.Version, links.Lookup(Message.Id)?.Version);
    }

    // Edit: the record in the thread was posted but the update in place keeps failing: a retry must not add another record each time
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

    // Shutting the relay down must not hang on waiting for Slack to come back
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

    // Slack's rate limit is not an exception but HTTP 429 + {"ok":false,"error":"ratelimited"}: retry it too, or the message is lost
    [Fact]
    public async Task Rate_limited_post_is_retried()
    {
        var slack = new ScriptedSlack(RateLimited, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // The body of a 429 isn't always JSON: look at the status code first, so parsing doesn't fail and use up retries as an ordinary error
    [Fact]
    public async Task Rate_limit_without_a_json_body_does_not_use_up_retries()
    {
        var html = (HttpStatusCode.TooManyRequests, "<html>slow down</html>");
        var slack = new ScriptedSlack(html, html, html, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // A rate limit always passes: wait as long as Slack says, without counting a retry (an ordinary error is only retried twice, and three rate limits in a row have to be survived too)
    [Fact]
    public async Task Rate_limit_does_not_use_up_retries()
    {
        var slack = new ScriptedSlack(RateLimited, RateLimited, RateLimited, Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(4, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // An error of Slack's own (ok:false + internal_error) is temporary: retry it like a network error
    [Fact]
    public async Task Slack_internal_error_is_retried()
    {
        var slack = new ScriptedSlack(Error("internal_error"), Ok);
        var (worker, links) = Worker(slack);

        await worker.RelayWithRetryAsync(Message, Routes, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, slack.Posts);
        Assert.Equal("111.222", links.Lookup(Message.Id)?.Ts);
    }

    // Edit: when chat.update is refused, Slack still has the old version, so the link must not record the new one (or it would look as if it had been updated)
    [Fact]
    public async Task Failed_edit_keeps_the_shown_version()
    {
        // The record in the thread succeeds, and the update in place is refused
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
            new SseEventSource(new GatewayEventStream(unused, NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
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
            RateLimitFallback = TimeSpan.Zero,
        };
        return (worker, links);
    }

    /// <summary>Responses of the methods used to check the channel before a retry; null for any other. <paramref name="posted"/> is the Teams message already in the channel.</summary>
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

    /// <summary>
    /// Fake Slack that remembers what was posted: reading the channel or a thread returns the earlier posts (with their metadata).
    /// <see cref="Fail"/> decides by method and call number what goes wrong this time; null responds normally.
    /// </summary>
    private sealed class RememberingSlack : HttpMessageHandler
    {
        public Func<string, int, Fault?> Fail { get; init; } = (_, _) => null;

        public Dictionary<string, int> Calls { get; } = [];

        public List<StoredMessage> Messages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var method = request.RequestUri!.Segments[^1];
            var nth = Calls[method] = Calls.GetValueOrDefault(method) + 1;
            var fault = Fail(method, nth);
            if (fault == Fault.Unreachable)
                throw new HttpRequestException("Slack is temporarily unreachable");
            if (fault is { Body: { } body })
                return Json(fault.Status, body);

            var answer = method switch
            {
                "auth.test" => """{"ok":true,"user_id":"UBOT","bot_id":"BBOT"}""",
                "conversations.history" => Listing(Messages.Where(m => m.ThreadTs is null)),
                "conversations.replies" => Listing(Messages.Where(m => m.ThreadTs is not null)),
                "chat.postMessage" => Post(await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)),
                _ => """{"ok":true}""",
            };
            return fault == Fault.ResponseLost ? throw new TaskCanceledException("The request timed out", new TimeoutException()) : Json(HttpStatusCode.OK, answer);
        }

        private string Post(JsonElement body)
        {
            var ts = $"200.{Messages.Count}";
            Messages.Add(new(ts,
                body.TryGetProperty("thread_ts", out var thread) ? thread.GetString() : null,
                body.GetProperty("text").GetString()!,
                body.TryGetProperty("metadata", out var metadata) ? metadata : null));
            return JsonSerializer.Serialize(new { ok = true, ts });
        }

        private static string Listing(IEnumerable<StoredMessage> messages) => JsonSerializer.Serialize(new
        {
            ok = true,
            messages = messages.Select(m => new { ts = m.Ts, thread_ts = m.ThreadTs, text = m.Text, bot_id = "BBOT", metadata = m.Metadata }),
        });

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed record StoredMessage(string Ts, string? ThreadTs, string Text, JsonElement? Metadata);

    private sealed record Fault(HttpStatusCode Status, string? Body, string Kind = "answer")
    {
        /// <summary>Can't be reached: nothing was done.</summary>
        public static readonly Fault Unreachable = new(default, null, "unreachable");

        /// <summary>It was done, but the response never came (timeout).</summary>
        public static readonly Fault ResponseLost = new(default, null, "lost");

        public static Fault Answer(HttpStatusCode status, string body) => new(status, body);

        public static Fault Error(string error) => new(HttpStatusCode.OK, $$"""{"ok":false,"error":"{{error}}"}""");
    }

    /// <summary>The first post worked, but its response never came (timeout); posting again makes a second one.</summary>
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
    /// Gives the listed responses in order when posting or updating a message (a 429 has <c>Retry-After: 0</c>, so tests don't really wait), and then keeps repeating the last one;
    /// <c>auth.test</c> and <c>conversations.history</c>, which check the channel before a retry, always succeed with an empty channel.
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

    /// <summary>A network error for the first <paramref name="failures"/> times, then success from Slack.</summary>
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
