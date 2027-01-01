using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// The resume point after a relay restart = the newest Teams message relayed to Slack. Looking only at recent history,
/// the resume point falls back to "now" when nothing was relayed recently, and the events the gateway published during the downtime are lost.
/// </summary>
public class RelayResumeTests
{
    private const string Relayed = """
        {"ok":true,"messages":[{"ts":"1792000000.000100","text":"*Bob*:\nhi","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
        """;
    private const string Empty = """{"ok":true,"messages":[]}""";

    // Nothing relayed in the last 24 hours (a quiet chat, a weekend, Slack just cleaned up): look for the newest in older history and resume from it
    [Fact]
    public async Task Resume_point_comes_from_older_history_when_nothing_was_relayed_recently()
    {
        var (worker, links, slack) = Worker();
        slack.Respond = uri => !uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) ? null
            : uri.Query.Contains("oldest=", StringComparison.Ordinal) ? Empty : Relayed;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Equal("T1", links.NewestTeamsId());
    }

    // Found in recent history: no need to look further back
    [Fact]
    public async Task Recent_history_needs_no_older_lookup()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["conversations.history"] = Relayed;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Equal("T1", links.NewestTeamsId());
        Assert.Single(slack.Requests, r => r.Method == "conversations.history");
    }

    // Nothing was ever relayed in the channel (first startup): no resume point, start from now
    [Fact]
    public async Task No_relayed_message_at_all_leaves_no_resume_point()
    {
        var (worker, links, slack) = Worker();
        slack.Responses["conversations.history"] = Empty;

        await worker.WarmupLinksAsync(Routes, null, 24, TestContext.Current.CancellationToken);

        Assert.Null(links.NewestTeamsId());
    }

    // A reply from Slack has to know which chat it goes to: one channel can belong to several chats, so the metadata carries the chat id together with the Teams id
    [Fact]
    public async Task Relayed_message_metadata_carries_the_chat()
    {
        var (worker, _, slack) = Worker();
        var message = new MessageDto("1792640000000", "19:x@thread.v2", "8:bob", "Bob", "Text", "hi", 1, DateTimeOffset.UtcNow, 1792640000000);

        await worker.RelayWithRetryAsync(message, Routes, null, TestContext.Current.CancellationToken);

        var post = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal("19:x@thread.v2", post.Body.GetProperty("metadata").GetProperty("event_payload").GetProperty("chat").GetString());
    }

    // The backfill after a restart remembers the chat as well; metadata without a version or a chat doesn't count as a relayed message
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

    // Another bot in the same channel (a second one for local development, say) also carries teams_relay metadata: only what our own bot posted counts, so the resume point can't jump to someone else's progress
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

    // auth.test fails for a moment at a restart: wait until we know which bot we are before backfilling. Going on without the filter would take another bot's messages for ours and move the resume point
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

    // Where to resume comes from the links the backfill restores: reading events first would lose the downtime
    [Fact]
    public async Task Events_are_read_only_after_the_warmup()
    {
        var slack = new RecordingSlack { BeforeRespondAsync = (_, _, ct) => Task.Delay(50, ct) };
        slack.Responses["conversations.history"] = """
            {"ok":true,"messages":[{"ts":"1792000000.000100","text":"*Bob*:\nhi","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"T1","version":1,"chat":"19:x@thread.v2"}}}]}
            """;
        var links = new MessageLinks();
        var source = new ResumePointSource();
        var worker = new RelayWorker(source, RelayFakes.Slack(slack), new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links, RelayFakes.Sends(slack, links), RelayFakes.Bot(slack), RelayFakes.Account(),
            Options.Create(new RelayOptions { Slack = { BotToken = "xoxb-1", DefaultChannel = "C1" } }), NullLogger<RelayWorker>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("T1", source.ResumedAfter);
    }

    /// <summary>A source without events: records where the worker asked it to resume.</summary>
    private sealed class ResumePointSource : IEventSource
    {
        public string? ResumedAfter { get; private set; }

        public bool Connected => true;

        public async IAsyncEnumerable<StreamEvent> ReadAsync(IReadOnlyCollection<string>? chats, string? resumeAfter, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ResumedAfter = resumeAfter;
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
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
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
