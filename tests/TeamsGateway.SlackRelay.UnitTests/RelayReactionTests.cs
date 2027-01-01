using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// Someone adds / removes a reaction in Teams: a comment in the thread says who did what, and the bot adds / removes the same Slack emoji on the original message.
/// The comment carries the gateway's event sequence number, so the same event sent again after a relay restart isn't posted twice.
/// </summary>
public class RelayReactionTests
{
    private const string MessageId = "1792640000000";
    private const long Seq = 42;

    private static ReactionDto Reaction(string emoji, bool added, int count, string? name = "Alice") =>
        new(MessageId, "19:x@thread.v2", emoji, "8:alice", name, added, DateTimeOffset.UtcNow, count);

    [Fact]
    public async Task Added_reaction_is_noted_in_thread_and_mirrored()
    {
        var slack = await RelayAsync(Reaction("1f440_eyes", added: true, count: 1));

        var reply = slack.Requests.Single(r => r.Method == "chat.postMessage");
        Assert.Equal("111.222", reply.Body.GetProperty("thread_ts").GetString());
        Assert.Equal("*Alice* reacted 👀", reply.Body.GetProperty("text").GetString());
        var react = slack.Requests.Single(r => r.Method == "reactions.add");
        Assert.Equal(("C1", "111.222", "eyes"),
            (react.Body.GetProperty("channel").GetString(), react.Body.GetProperty("timestamp").GetString(), react.Body.GetProperty("name").GetString()));
    }

    // Others still have it: only comment, and leave the bot's emoji on
    [Fact]
    public async Task Removed_reaction_keeps_mirror_while_others_still_react()
    {
        var slack = await RelayAsync(Reaction("heart", added: false, count: 1));

        Assert.Equal("*Alice* removed ❤️", slack.Requests.Single(r => r.Method == "chat.postMessage").Body.GetProperty("text").GetString());
        Assert.DoesNotContain(slack.Requests, r => r.Method.StartsWith("reactions.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Last_removal_takes_the_mirror_away()
    {
        var slack = await RelayAsync(Reaction("heart", added: false, count: 0));

        Assert.Equal("heart", slack.Requests.Single(r => r.Method == "reactions.remove").Body.GetProperty("name").GetString());
    }

    // A message sent to Teams from the top level has the bot's status emoji on it: removing a Teams reaction of the same name must not take it off
    [Fact]
    public async Task Human_send_status_reaction_is_not_removed_by_mirroring()
    {
        var (worker, slack) = Worker(sentEmoji: "+1", byBot: false);

        await worker.RelayReactionAsync(Reaction("like", added: false, count: 0), Seq, TestContext.Current.CancellationToken);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.DoesNotContain(slack.Requests, r => r.Method.StartsWith("reactions.", StringComparison.Ordinal));
    }

    // The comment with the same sequence number in the thread is from another bot (in a shared channel): it isn't ours, so still post
    [Fact]
    public async Task Reaction_notes_from_another_bot_do_not_count()
    {
        var (worker, slack) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";
        slack.Responses["conversations.replies"] = """
            {"ok":true,"messages":[{"ts":"111.222","text":"*Bob*:\nhello"},
              {"ts":"111.300","bot_id":"BOTHER","text":"*Alice* reacted","metadata":{"event_type":"teams_reaction","event_payload":{"seq":42}}}]}
            """;

        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // An ordinary message relayed by the bot: when the sent emoji is set to +1, a like in Teams is still mirrored as 👍
    [Fact]
    public async Task Status_emoji_is_still_mirrored_on_a_relayed_message()
    {
        var (worker, slack) = Worker(sentEmoji: "+1", byBot: true);

        await worker.RelayReactionAsync(Reaction("like", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.Equal("+1", slack.Requests.Single(r => r.Method == "reactions.add").Body.GetProperty("name").GetString());
    }

    // A message a person sent from Slack: a Teams reaction with the same name as the status isn't mirrored either (only commented), so removing it doesn't take the bot's off too
    [Fact]
    public async Task Status_emoji_added_in_teams_is_not_mirrored_on_a_human_send()
    {
        var (worker, slack) = Worker(sentEmoji: "+1", byBot: false);

        await worker.RelayReactionAsync(Reaction("like", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.DoesNotContain(slack.Requests, r => r.Method.StartsWith("reactions.", StringComparison.Ordinal));
    }

    // A message a person sent from Slack: reactions that have nothing to do with the status are still mirrored
    [Fact]
    public async Task Other_emoji_is_mirrored_on_a_human_send()
    {
        var (worker, slack) = Worker(sentEmoji: "+1", byBot: false);

        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.Equal("heart", slack.Requests.Single(r => r.Method == "reactions.add").Body.GetProperty("name").GetString());
    }

    // A failed reaction on the original message only logs a warning: the thread comment is still posted, and the whole event isn't retried
    [Fact]
    public async Task Failed_reaction_mirror_is_best_effort()
    {
        var (worker, slack) = Worker();
        slack.RespondToBody = (method, _) =>
            method == "reactions.add" ? """{"ok":false,"error":"internal_error"}""" : null;

        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // No matching Slack emoji: the comment stays (showing the raw code) and no native reaction is added
    [Fact]
    public async Task Unknown_emoji_is_noted_without_mirror()
    {
        var slack = await RelayAsync(Reaction("likeWithFaceMSER", added: true, count: 1, name: null));

        Assert.Equal("*Someone* reacted (likeWithFaceMSER)", slack.Requests.Single(r => r.Method == "chat.postMessage").Body.GetProperty("text").GetString());
        Assert.DoesNotContain(slack.Requests, r => r.Method.StartsWith("reactions.", StringComparison.Ordinal));
    }

    // That message was never relayed: there is nowhere to put it, so do nothing
    [Fact]
    public async Task Reaction_on_unrelayed_message_is_ignored()
    {
        var slack = await RelayAsync(Reaction("heart", added: true, count: 1) with { MessageId = "999" });

        Assert.Empty(slack.Requests);
    }

    // The comment carries the event's sequence number, so a later repeat can be recognized
    [Fact]
    public async Task Note_carries_the_event_seq()
    {
        var slack = await RelayAsync(Reaction("heart", added: true, count: 1));

        var metadata = slack.Requests.Single(r => r.Method == "chat.postMessage").Body.GetProperty("metadata");
        Assert.Equal("teams_reaction", metadata.GetProperty("event_type").GetString());
        Assert.Equal(Seq, metadata.GetProperty("event_payload").GetProperty("seq").GetInt64());
    }

    // After a relay restart, resuming from afterMessage sends the reaction events again: a sequence number that already has a comment in the thread isn't posted again, while the native reaction still is (idempotent)
    [Fact]
    public async Task Replayed_reaction_already_noted_in_thread_is_not_noted_again()
    {
        var (worker, slack) = Worker();
        // The first item of conversations.replies is the original message itself, and the replies come after it; seq 42 = Seq
        slack.Responses["conversations.replies"] = """
            {"ok":true,"messages":[
              {"ts":"111.222","text":"*Bob*:\nhello","metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"1792640000000"}}},
              {"ts":"111.300","text":"*Alice* reacted ❤️","metadata":{"event_type":"teams_reaction","event_payload":{"seq":42}}}
            ]}
            """;

        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Single(slack.Requests, r => r.Method == "reactions.add");
    }

    // Sent again within the same relay process (SSE reconnects): memory knows it was posted, so Slack's thread isn't read again either
    [Fact]
    public async Task Same_event_twice_is_noted_once_and_thread_is_read_once()
    {
        var (worker, slack) = Worker();
        var ct = TestContext.Current.CancellationToken;

        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, ct);
        await worker.RelayReactionAsync(Reaction("heart", added: true, count: 1), Seq, ct);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Single(slack.Requests, r => r.Method == "conversations.replies");
    }

    // No event sequence number (SSE gave no id): nothing to deduplicate by, so post it, without reading the thread
    [Fact]
    public async Task Reaction_without_seq_is_noted_without_reading_thread()
    {
        var slack = await RelayAsync(Reaction("heart", added: true, count: 1), seq: null);

        Assert.False(slack.Requests.Single(r => r.Method == "chat.postMessage").Body.TryGetProperty("metadata", out _));
        Assert.DoesNotContain(slack.Requests, r => r.Method == "conversations.replies");
    }

    private static async Task<RecordingSlack> RelayAsync(ReactionDto reaction, long? seq = Seq)
    {
        var (worker, slack) = Worker();
        await worker.RelayReactionAsync(reaction, seq, TestContext.Current.CancellationToken);
        return slack;
    }

    private static (RelayWorker Worker, RecordingSlack Slack) Worker(string sentEmoji = "outbox_tray", bool byBot = true)
    {
        var slack = new RecordingSlack();
        var links = new MessageLinks();
        links.Remember(MessageId, "C1", "111.222", "*Bob*:\nhello", long.Parse(MessageId), byBot: byBot);
        var options = new RelayOptions { Slack = { SentEmoji = sentEmoji } };
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            new SlackClient(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slack, links, options),
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(options),
            NullLogger<RelayWorker>.Instance);
        return (worker, slack);
    }
}
