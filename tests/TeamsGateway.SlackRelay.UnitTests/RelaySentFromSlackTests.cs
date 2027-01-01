using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// When something sent from Slack is pushed back by Teams (ADR 0012): one sent at the top level already stands for the message in Teams and isn't posted again; one sent in a thread is posted to the top level like any other message.
/// The push may come before the API's response, and the relay may have restarted in between; both have to be recognized.
/// </summary>
public class RelaySentFromSlackTests
{
    private const string Chat = "19:a@thread.v2";
    private const string Ts = "1729834567.123456";
    private const string ClientMessageId = "1729834567123456";
    private const string TeamsId = "1793220563903";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Dictionary<string, string> Routes => new() { [Chat] = "C1" };

    [Fact]
    public async Task Top_level_send_is_not_posted_again()
    {
        var (worker, slack, links, sends) = Worker();
        sends.Register(ClientMessageId, "C1", Ts, inThread: false);

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Contains(slack.Requests, r => r.Method == "reactions.add" && r.Body.GetProperty("name").GetString() == "outbox_tray");
        Assert.Equal(("C1", Ts, false), (links.Lookup(TeamsId)?.Channel, links.Lookup(TeamsId)?.Ts, links.Lookup(TeamsId)?.ByBot));
    }

    // Teams has no threads: what was sent in a thread has to be posted to the top level by the bot, so that the top level shows the whole Teams chat
    [Fact]
    public async Task Thread_send_is_posted_to_the_top_level()
    {
        var (worker, slack, _, sends) = Worker();
        sends.Register(ClientMessageId, "C1", Ts, inThread: true);

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        var post = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.False(post.Body.TryGetProperty("thread_ts", out _));
    }

    // The relay restarted during a send: memory has nothing and the message still shows ⏳, but it is recognized all the same and not posted again
    [Fact]
    public async Task Send_is_recognised_after_a_restart()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        slack.Responses["reactions.get"] = """
            {"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"hourglass_flowing_sand","users":["UBOT"],"count":1}]}}
            """;

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.False(links.Lookup(TeamsId)?.ByBot);
    }

    // Checking the reactions is rate limited: that must not mean "not sent from Slack", or the channel gets an extra message
    [Fact]
    public async Task Send_is_not_posted_again_when_reading_its_status_fails_once()
    {
        var (worker, slack, _, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        var reads = 0;
        slack.Respond = uri => uri.Segments[^1] != "reactions.get" ? null : ++reads == 1
            ? """{"ok":false,"error":"internal_error"}"""
            : """{"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}""";

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.Equal(2, reads);
        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // An edit event comes first after a restart: once the link is restored, the edit in Teams still has to be reported
    [Fact]
    public async Task Recovered_top_level_send_edit_is_posted_to_its_thread()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        slack.Responses["reactions.get"] = """
            {"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}
            """;

        await worker.RelayWithRetryAsync(
            Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        var note = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage").Body;
        Assert.Equal(Ts, note.GetProperty("thread_ts").GetString());
        Assert.StartsWith("_Edited in Teams_", note.GetProperty("text").GetString());
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // A deletion event comes first after a restart: once the link is restored, Deleted in Teams is posted in the message's thread all the same (it has no content, and the check for empty content must not stop it)
    [Fact]
    public async Task Recovered_top_level_send_deletion_is_posted_to_its_thread()
    {
        var (worker, slack, _, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        slack.Responses["reactions.get"] = """
            {"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}
            """;

        await worker.RelayWithRetryAsync(
            Echo() with { Content = null, Version = 1793220599999, Deleted = true }, Routes, null, Ct);

        var note = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage").Body;
        Assert.Equal(Ts, note.GetProperty("thread_ts").GetString());
        Assert.StartsWith("_Deleted in Teams_", note.GetProperty("text").GetString());
    }

    // When Slack didn't post the edit notice, the version must not move on, or the same event would count as handled when it is replayed
    [Fact]
    public async Task Failed_edit_note_does_not_advance_the_link_version()
    {
        var (worker, slack, links, _) = Worker();
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        slack.RespondToBody = (method, _) =>
            method == "chat.postMessage" ? """{"ok":false,"error":"channel_not_found"}""" : null;
        var edited = Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true };

        await worker.RelayWithRetryAsync(edited, Routes, null, Ct);

        Assert.Null(links.Lookup(TeamsId)?.Version);
        slack.RespondToBody = null;
        await worker.RelayWithRetryAsync(edited, Routes, null, Ct);

        Assert.Equal(2, slack.Requests.Count(r => r.Method == "chat.postMessage"));
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // Not sent from Slack (from MCP, say, with a 19-digit id): the bot relays it like any Teams → Slack message, without asking Slack
    [Fact]
    public async Task Other_sends_are_relayed_as_usual()
    {
        var (worker, slack, _, _) = Worker();

        await worker.RelayWithRetryAsync(Echo() with { ClientMessageId = "1234567890123456789" }, Routes, null, Ct);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.DoesNotContain(slack.Requests, r => r.Method == "reactions.get");
    }

    // A message sent at the top level was edited in Teams: the bot can't change a person's message, so the new version goes in its thread
    [Theory]
    [InlineData(false, "_Edited in Teams_")]
    [InlineData(true, "_Deleted in Teams_")]
    public async Task Teams_edit_of_a_top_level_send_goes_to_its_thread(bool deleted, string label)
    {
        var (worker, slack, links, _) = Worker();
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        var edited = Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = !deleted, Deleted = deleted };

        await worker.RelayWithRetryAsync(edited, Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.update");
        var note = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage").Body;
        Assert.Equal(Ts, note.GetProperty("thread_ts").GetString());
        Assert.StartsWith(label, note.GetProperty("text").GetString());
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // After a restart the gateway sends an earlier edit again: this version is already in the thread (see the comment's metadata), so don't post it after every restart
    [Fact]
    public async Task Edit_already_noted_is_not_posted_again_after_a_restart()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        slack.Responses["reactions.get"] = """
            {"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}
            """;
        slack.Responses["conversations.replies"] = """
            {"ok":true,"messages":[{"ts":"1729834567.123456","user":"UME","text":"hello"},
              {"ts":"1729834600.000100","bot_id":"B1","text":"_Edited in Teams_","metadata":{"event_type":"teams_edit_note","event_payload":{"teams_id":"1793220563903","version":1793220599999}}}]}
            """;

        await worker.RelayWithRetryAsync(Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // What is in the thread is an older version, or a comment about another message: this edit hasn't been posted, so post it
    [Theory]
    [InlineData("1793220563903", 1793220580000)]
    [InlineData("1793220000000", 1793220599999)]
    public async Task Newer_or_other_edit_is_still_posted_after_a_restart(string notedId, long notedVersion)
    {
        var (worker, slack, links, _) = Worker();
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        slack.Responses["conversations.replies"] = $$$$"""
            {"ok":true,"messages":[{"ts":"1729834600.000100","bot_id":"B1","text":"_Edited in Teams_",
              "metadata":{"event_type":"teams_edit_note","event_payload":{"teams_id":"{{{{notedId}}}}","version":{{{{notedVersion}}}}}}}]}
            """;

        await worker.RelayWithRetryAsync(Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // Sent at the top level: the link was recorded on the API's response, but changing the emoji failed. The link is there when the push comes back, and the emoji still has to be tried again, or it stays at ⏳ forever
    [Fact]
    public async Task Echo_retries_a_failed_status_swap_for_a_top_level_send()
    {
        var (worker, slack, links, sends) = Worker();
        var send = sends.Register(ClientMessageId, "C1", Ts, inThread: false);
        slack.RespondToBody = (method, _) => method == "reactions.add" ? """{"ok":false,"error":"internal_error"}""" : null;
        await Assert.ThrowsAsync<SlackTransientException>(() => sends.ConfirmAsync(send, TeamsId, Chat, Ct));
        Assert.NotNull(links.Lookup(TeamsId));
        slack.RespondToBody = null;

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.True(send.Confirmed);
        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // Changing the emoji on the push back fails again (not rate limited): a warning is enough, without retrying the whole event and blocking those behind it
    [Fact]
    public async Task Failed_status_retry_on_echo_does_not_stall_the_stream()
    {
        var (worker, slack, links, sends) = Worker();
        var send = sends.Register(ClientMessageId, "C1", Ts, inThread: false);
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        slack.RespondToBody = (method, _) => method == "reactions.add" ? """{"ok":false,"error":"message_not_found"}""" : null;

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct).WaitAsync(TimeSpan.FromSeconds(1), Ct);

        Assert.Single(slack.Requests, r => r.Method == "reactions.add");
        Assert.False(send.Confirmed);
    }

    // A push back of something sent in a thread is rate limited: the whole event waits and runs again (nothing is posted yet); it must not be swallowed
    [Fact]
    public async Task Rate_limited_status_swap_retries_the_whole_thread_echo()
    {
        var (worker, slack, _, sends) = Worker(rateLimitFallback: TimeSpan.Zero);
        var send = sends.Register(ClientMessageId, "C1", Ts, inThread: true);
        var limited = true;
        slack.RespondToBody = (method, _) =>
        {
            if (method != "reactions.add" || !limited)
                return null;
            limited = false;
            return """{"ok":false,"error":"ratelimited"}""";
        };

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.True(send.Confirmed);
        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // "Edited in Teams" in the thread is from another bot (in a shared channel): that doesn't count as posted, so post it
    [Fact]
    public async Task Edit_note_from_another_bot_does_not_count()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        slack.Responses["conversations.replies"] = """
            {"ok":true,"messages":[{"ts":"1729834600.000100","bot_id":"BOTHER","text":"_Edited in Teams_",
              "metadata":{"event_type":"teams_edit_note","event_payload":{"teams_id":"1793220563903","version":1793220599999}}}]}
            """;

        await worker.RelayWithRetryAsync(Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // "Edited in Teams" is posted with the Teams id and version, so that it can be recognized after a restart
    [Fact]
    public async Task Edit_note_carries_the_version_it_shows()
    {
        var (worker, slack, links, _) = Worker();
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);

        await worker.RelayWithRetryAsync(Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        var payload = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage").Body.GetProperty("metadata");
        Assert.Equal("teams_edit_note", payload.GetProperty("event_type").GetString());
        Assert.Equal((TeamsId, 1793220599999L),
            (payload.GetProperty("event_payload").GetProperty("teams_id").GetString(), payload.GetProperty("event_payload").GetProperty("version").GetInt64()));
    }

    // Something sent in a thread is pushed back and changing its emoji fails (it was just deleted, say): the emoji is only for display, and the message is in Teams, so it still goes to the top level
    [Fact]
    public async Task Thread_send_is_posted_even_when_its_status_emoji_fails()
    {
        var (worker, slack, _, sends) = Worker();
        sends.Register(ClientMessageId, "C1", Ts, inThread: true);
        slack.RespondToBody = (method, _) => method == "reactions.add" ? """{"ok":false,"error":"message_not_found"}""" : null;

        await worker.RelayWithRetryAsync(Echo(), Routes, null, Ct);

        Assert.Single(slack.Requests, r => r.Method == "chat.postMessage");
    }

    // The new version in Teams matches what Slack has now (synced from Slack, ADR 0013): post no note, but record the version; a later change in Teams is posted as usual
    [Fact]
    public async Task Teams_edit_that_matches_slack_is_not_posted()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["conversations.history"] = SlackMessage("fixed");
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);
        var synced = Echo() with { Content = "<p>fixed</p>\r\n", Version = 1793220599999, Edited = true };

        await worker.RelayWithRetryAsync(synced, Routes, null, Ct);
        await worker.RelayWithRetryAsync(synced, Routes, null, Ct);
        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);

        await worker.RelayWithRetryAsync(synced with { Content = "<p>again</p>", Version = 1793220600000 }, Routes, null, Ct);
        var note = Assert.Single(slack.Requests, r => r.Method == "chat.postMessage").Body;
        Assert.StartsWith("_Edited in Teams_", note.GetProperty("text").GetString());
    }

    // After a relay restart the gateway sends an edit that was synced from Slack again: memory has nothing, and it is recognized because Slack's current content is the same
    [Fact]
    public async Task Replayed_synced_edit_after_a_restart_is_not_posted()
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        slack.Responses["reactions.get"] = """
            {"ok":true,"type":"message","message":{"ts":"1729834567.123456","user":"UME","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}
            """;
        slack.Responses["conversations.history"] = SlackMessage("fixed");

        await worker.RelayWithRetryAsync(Echo() with { Content = "<p>fixed</p>", Version = 1793220599999, Edited = true }, Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
        Assert.Equal(1793220599999, links.Lookup(TeamsId)?.Version);
    }

    // Already deleted in Slack: if it is deleted in Teams too, they agree; if it was only edited in Teams, there is nowhere to post it (a deleted message has no thread)
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Teams_change_of_a_message_deleted_in_slack_is_not_posted(bool deleted)
    {
        var (worker, slack, links, _) = Worker();
        slack.Responses["conversations.history"] = """{"ok":true,"messages":[]}""";
        links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);

        await worker.RelayWithRetryAsync(
            Echo() with { Content = deleted ? "" : "<p>fixed</p>", Version = 1793220599999, Edited = !deleted, Deleted = deleted }, Routes, null, Ct);

        Assert.DoesNotContain(slack.Requests, r => r.Method == "chat.postMessage");
    }

    /// <summary>What the message a person sent from Slack's top level (starting with @bot) looks like now.</summary>
    private static string SlackMessage(string text) => $$"""
        {"ok":true,"messages":[{"ts":"{{Ts}}","user":"UME","text":"<@UBOT> {{text}}",
          "blocks":[{"type":"rich_text","elements":[{"type":"rich_text_section","elements":[{"type":"user","user_id":"UBOT"},{"type":"text","text":" {{text}}"}]}]}]}]}
        """;

    private static MessageDto Echo() =>
        new(TeamsId, Chat, "8:me", "Me", "RichText/Html", "<p>hello</p>", 1, DateTimeOffset.FromUnixTimeSeconds(1729834567 + 30), long.Parse(TeamsId),
            ClientMessageId: ClientMessageId);

    private static (RelayWorker Worker, RecordingSlack Slack, MessageLinks Links, SendTracker Sends) Worker(TimeSpan? rateLimitFallback = null)
    {
        var slack = new RecordingSlack();
        // The message is still in Slack with the content it was sent with: only a different one in Teams gets a note
        slack.Responses["conversations.history"] = SlackMessage("hello");
        var links = new MessageLinks();
        var options = new RelayOptions { Slack = { AppToken = "xapp-1" } };
        var sends = RelayFakes.Sends(slack, links, options);
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            RelayFakes.Slack(slack),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            sends,
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(options),
            NullLogger<RelayWorker>.Instance)
        {
            RateLimitFallback = rateLimitFallback ?? TimeSpan.FromSeconds(30),
        };
        return (worker, slack, links, sends);
    }
}
