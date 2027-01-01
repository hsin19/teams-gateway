using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>The flow of sending from Slack to Teams: @bot → confirmation → Send / Cancel / Retry (ADR 0012). Slack and the gateway are both fake.</summary>
public partial class SlackSenderTests
{
    private const string Chat = "19:a@thread.v2";
    private const string Ts = "1729834567.123456";
    private const string ClientMessageId = "1729834567123456";
    private const string ThreadTs = "1729830000.000100";
    private const string TeamsId = "1793220563903";
    private const string ResponseUrl = "https://hooks.slack.com/actions/T1/1/respond";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // @bot within a sentence is talk about the bot itself: ignore it
    [Fact]
    public async Task Mention_in_the_middle_is_ignored()
    {
        var s = Create();

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "hey <@UBOT> look", Ts, "C1"), Ct);

        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "chat.postEphemeral");
    }

    // Someone not on the allowlist: explain, without buttons
    [Fact]
    public async Task Someone_not_on_the_list_is_told_so()
    {
        var s = Create();

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UOTHER", "<@UBOT> hi", Ts, "C1"), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Equal("UOTHER", ephemeral.GetProperty("user").GetString());
        Assert.Contains("not on the list", ephemeral.GetProperty("text").GetString());
        Assert.False(ephemeral.TryGetProperty("blocks", out _));
    }

    // Top level, in a channel that belongs to one chat: the confirmation names the group and shows a preview, and the buttons only carry the channel and ts
    [Fact]
    public async Task Top_level_mention_asks_for_confirmation()
    {
        var s = Create();

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "<@UBOT> hello", Ts, "C1"), Ct);

        var blocks = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body.GetProperty("blocks");
        var text = blocks[0].GetProperty("text").GetProperty("text").GetString();
        Assert.Contains("Team A", text);
        Assert.Contains("> hello", text);
        var buttons = blocks[1].GetProperty("elements");
        Assert.Equal(("send", "C1|1729834567.123456|"), (buttons[0].GetProperty("action_id").GetString(), buttons[0].GetProperty("value").GetString()));
        Assert.Equal("cancel", buttons[1].GetProperty("action_id").GetString());
    }

    // Reading the message for the preview fails: preview the text in the event instead, and still show the confirmation (Send reads it again anyway)
    [Fact]
    public async Task Preview_falls_back_to_the_event_text_when_reading_fails()
    {
        var s = Create();
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) ? """{"ok":false,"error":"internal_error"}""" : null;

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "<@UBOT> hello", Ts, "C1"), Ct);

        var blocks = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body.GetProperty("blocks");
        Assert.Contains("> hello", blocks[0].GetProperty("text").GetProperty("text").GetString());
    }

    // The channel isn't connected to a Teams chat: give the real reason, not hidden behind the error from reading the message (retrying that wouldn't help)
    [Fact]
    public async Task Unlinked_channel_is_reported_even_when_reading_fails()
    {
        var s = Create();
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) ? """{"ok":false,"error":"missing_scope"}""" : null;

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "<@UBOT> hello", Ts, "C9"), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Contains("isn't linked", ephemeral.GetProperty("text").GetString());
    }

    // DefaultChannel takes every chat: at the top level it isn't clear which one to send to, so ask to send from a thread
    [Fact]
    public async Task Top_level_in_the_default_channel_cannot_send()
    {
        var s = Create(slack =>
        {
            slack.Routes.Clear();
            slack.DefaultChannel = "C1";
        });

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "<@UBOT> hello", Ts, "C1"), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Contains("Reply in the thread", ephemeral.GetProperty("text").GetString());
    }

    // Send: reads the message again, turns it into HTML, and uses the ts without its dot as clientMessageId; ⏳ → sent, the confirmation goes away, and a top-level message goes into the links
    [Fact]
    public async Task Send_posts_html_and_marks_the_message_sent()
    {
        var s = Create();

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        var post = Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Equal($"/v1/chats/{Chat}/messages", post.Path);
        var body = JsonDocument.Parse(post.Body).RootElement;
        Assert.Equal("<p>hello</p>", body.GetProperty("html").GetString());
        Assert.Equal(ClientMessageId, body.GetProperty("clientMessageId").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("replyToId").ValueKind);

        Assert.Equal(["hourglass_flowing_sand", "outbox_tray"], Reactions(s, "reactions.add"));
        Assert.True(Responses(s)[^1].GetProperty("delete_original").GetBoolean());
        var link = s.Links.Lookup(TeamsId);
        Assert.Equal(("C1", Ts, false), (link?.Channel, link?.Ts, link?.ByBot));
    }

    // In a thread whose parent is a relayed Teams message: sent to the chat in the metadata as a quoted reply to it (also when the channel belongs to several chats)
    [Fact]
    public async Task Reply_in_a_teams_thread_becomes_a_quote_reply()
    {
        var s = Create(slack => slack.Routes.Add(new RelayOptions.ChannelRoute { Chat = "19:b@thread.v2", Channel = "C1" }));

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        var post = Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Equal($"/v1/chats/{Chat}/messages", post.Path);
        Assert.Equal("1793210000000", JsonDocument.Parse(post.Body).RootElement.GetProperty("replyToId").GetString());
        Assert.Null(s.Links.Lookup(TeamsId)); // one sent in a thread is posted by the bot when it is pushed back, and linked by its metadata
    }

    // The thread's parent was sent from Slack (the bot added 📤): it is a message in Teams, so a reply has to quote it, not go out as an ordinary message
    [Fact]
    public async Task Reply_under_a_message_sent_from_slack_quotes_it()
    {
        var s = Create();
        UseSentParent(s);
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""
            {"messages":[{"id":"1793200000000","conversationId":"{{Chat}}","clientMessageId":"{{SendTracker.ClientMessageId(ThreadTs)}}","sequenceId":1,"time":"2026-10-29T00:00:00Z"}]}
            """);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        var post = Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Equal($"/v1/chats/{Chat}/messages", post.Path);
        Assert.Equal("1793200000000", JsonDocument.Parse(post.Body).RootElement.GetProperty("replyToId").GetString());
    }

    // The parent can't be found in Teams (deleted there): don't send an ordinary message instead; say that it isn't sent
    [Fact]
    public async Task Reply_under_a_sent_message_missing_from_teams_is_refused()
    {
        var s = Create();
        UseSentParent(s);
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, """{"messages":[]}""");

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("Couldn't find this thread's message in Teams", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Stop once messages are older than the Slack message: otherwise the whole chat is paged through every time
    [Fact]
    public async Task Looking_for_a_sent_message_stops_before_the_slack_message()
    {
        var s = Create();
        UseSentParent(s);
        var before = DateTimeOffset.FromUnixTimeSeconds(long.Parse(ThreadTs.Split('.')[0])).AddHours(-1).ToUnixTimeMilliseconds();
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""
            {"messages":[{"id":"{{before}}","conversationId":"{{Chat}}","sequenceId":1,"time":"2026-10-29T00:00:00Z","version":{{before}}}],"nextCursor":"c1"}
            """);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.Single(s.Gateway.Requests, r => r.Method == "GET" && r.Path.EndsWith("/messages"));
        Assert.Contains("Couldn't find this thread's message in Teams", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Looking up the parent in Teams fails for a moment: it isn't clear what to quote, so don't send, and offer Retry
    [Fact]
    public async Task Lookup_failure_for_a_sent_parent_offers_a_retry()
    {
        var s = Create();
        UseSentParent(s);
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.InternalServerError, "{}");

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        var last = Responses(s)[^1];
        Assert.Contains("Couldn't work out where to send it", last.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("retry", last.GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // The thread's parent is a Teams message relayed by another bot (in a shared channel): its metadata isn't trusted, and it must not go to another chat by the channel's rule either, so just say that it isn't sent
    [Fact]
    public async Task Reply_under_another_bots_message_is_refused()
    {
        var s = Create();
        s.Slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("another Slack app", Responses(s)[^1].GetProperty("text").GetString());
    }

    // The thread's parent was relayed by our own bot but its metadata has no chat id: even when the channel belongs to one chat, don't guess from that; just say that it isn't sent
    [Fact]
    public async Task Reply_under_a_relayed_message_without_chat_is_refused()
    {
        var s = Create();
        var respond = s.Slack.Respond!;
        s.Slack.Respond = uri => respond(uri)?.Replace($",\"chat\":\"{Chat}\"", "", StringComparison.Ordinal);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("which chat", Responses(s)[^1].GetProperty("text").GetString());
    }

    // The same at @bot: the confirmation explains it directly, without a Send button
    [Fact]
    public async Task Mention_under_another_bots_message_gets_no_send_button()
    {
        var s = Create();
        s.Slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT","bot_id":"BME"}""";

        await s.Sender.OnMentionAsync(new SlackEvent("app_mention", "UME", "<@UBOT> hello", Ts, "C1", ThreadTs), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Contains("another Slack app", ephemeral.GetProperty("text").GetString());
        Assert.False(ephemeral.TryGetProperty("blocks", out _));
    }

    // The message is deleted after the confirmation: Slack returns another one, and after comparing the ts it isn't sent
    [Fact]
    public async Task Deleted_message_is_not_sent()
    {
        var s = Create(message: Message(ts: "1729834500.000001"));

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("gone", Responses(s)[^1].GetProperty("text").GetString());
    }

    // When the whole thread is gone it was deleted too, unlike "Slack can't be read right now": only the latter should ask for a retry
    [Fact]
    public async Task Message_in_a_deleted_thread_is_reported_as_gone()
    {
        var s = Create();
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.replies", StringComparison.Ordinal) ? """{"ok":false,"error":"thread_not_found"}""" : null;

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("gone", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Pressed by someone on the allowlist, but another person wrote the message: it must not go out under this person's name
    [Fact]
    public async Task Message_written_by_someone_else_is_not_sent()
    {
        var s = Create(message: Message().Replace("\"user\":\"UME\"", "\"user\":\"UOTHER\"", StringComparison.Ordinal));

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
    }

    // The bot's sent emoji is already there (a double click, a repeated event): don't send again
    [Fact]
    public async Task Already_sent_message_is_not_sent_again()
    {
        var s = Create(message: Message(reactions: """[{"name":"outbox_tray","users":["UBOT"],"count":1}]"""));

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("already sent", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Stuck at ⏳ with nobody sending (the relay restarted halfway last time): look in the chat first, and if it is there mark it as sent and don't send again
    [Fact]
    public async Task Leftover_hourglass_that_reached_teams_is_not_sent_again()
    {
        var s = Create(message: Message(reactions: """[{"name":"hourglass_flowing_sand","users":["UBOT"],"count":1}]"""));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""
            {"messages":[{"id":"{{TeamsId}}","conversationId":"{{Chat}}","clientMessageId":"{{ClientMessageId}}","sequenceId":1,"time":"2026-10-29T00:00:00Z"}]}
            """);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Equal(["outbox_tray"], Reactions(s, "reactions.add"));
        Assert.Contains("already sent", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Stuck at ⏳ and not in the chat either: it was never sent last time, so send as usual
    [Fact]
    public async Task Leftover_hourglass_that_never_reached_teams_is_sent()
    {
        var s = Create(message: Message(reactions: """[{"name":"hourglass_flowing_sand","users":["UBOT"],"count":1}]"""));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, """{"messages":[]}""");

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
    }

    // Pressed by someone else (not on the allowlist): don't send
    [Fact]
    public async Task Click_by_someone_not_on_the_list_sends_nothing()
    {
        var s = Create();

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|", user: "UOTHER"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
    }

    // The gateway returns 4xx: certainly not sent, so ⚠️ and Retry
    [Fact]
    public async Task Refused_send_offers_a_retry()
    {
        var s = Create();
        s.Gateway.Responses[$"POST /v1/chats/{Chat}/messages"] = (HttpStatusCode.BadRequest, """{"error":"nope"}""");

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Equal(["hourglass_flowing_sand", "warning"], Reactions(s, "reactions.add"));
        var last = Responses(s)[^1];
        Assert.Contains("refused", last.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("retry", last.GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // No result from the gateway (5xx / timeout), but the chat already has this clientMessageId: it was delivered, so no Retry (Teams doesn't deduplicate, and sending again makes two)
    [Fact]
    public async Task Unanswered_send_found_in_the_chat_counts_as_sent()
    {
        var s = Create();
        s.Gateway.Responses[$"POST /v1/chats/{Chat}/messages"] = (HttpStatusCode.BadGateway, "");
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""
            {"messages":[{"id":"{{TeamsId}}","conversationId":"{{Chat}}","clientMessageId":"{{ClientMessageId}}","sequenceId":1,"time":"2026-10-29T00:00:00Z"}]}
            """);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Equal(["hourglass_flowing_sand", "outbox_tray"], Reactions(s, "reactions.add"));
        Assert.NotNull(s.Links.Lookup(TeamsId));
    }

    // No result, and not in the chat yet either: offer Retry, which looks again first
    [Fact]
    public async Task Unanswered_send_missing_from_the_chat_offers_a_checked_retry()
    {
        var s = Create();
        s.Gateway.Responses[$"POST /v1/chats/{Chat}/messages"] = (HttpStatusCode.BadGateway, "");
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, """{"messages":[]}""");

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Equal(["hourglass_flowing_sand", "warning"], Reactions(s, "reactions.add"));
        Assert.Contains("Retry checks the chat again", Responses(s)[^1].GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());
    }

    // Keep ⏳ when the lookup fails; Retry has to look in the chat again first and must not POST right away
    [Fact]
    public async Task Unknown_send_outcome_is_preserved_and_retry_checks_before_posting()
    {
        var s = Create();
        s.Gateway.RespondAsync = (request, _) => Task.FromResult<(HttpStatusCode, string)?>(request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
            ? (HttpStatusCode.BadGateway, "")
            : null);
        var readHistory = s.Slack.Respond!;
        s.Slack.Respond = uri =>
        {
            var json = readHistory(uri);
            return uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal)
                   && s.Slack.Requests.Any(r => r.Method == "reactions.add" && r.Body.GetProperty("name").GetString() == "hourglass_flowing_sand")
                ? json?.Replace("\"blocks\"", "\"reactions\":[{\"name\":\"hourglass_flowing_sand\",\"users\":[\"UBOT\"],\"count\":1}],\"blocks\"", StringComparison.Ordinal)
                : json;
        };

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "reactions.remove" && r.Body.GetProperty("name").GetString() == "hourglass_flowing_sand");
        Assert.DoesNotContain("warning", Reactions(s, "reactions.add"));
        Assert.Contains("outcome unknown", Responses(s)[^1].GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);

        await s.Sender.OnActionAsync(Click("retry", $"C1|{Ts}|"), Ct);

        // The second lookup fails too: still unknown, so keep Retry (a new @bot would have a new ts, which would skip the check)
        Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        var last = Responses(s)[^1];
        Assert.Contains("checking the chat failed", last.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("retry", last.GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // SSE confirmed the delivery first: an empty lookup that comes back later must not turn the sent message into a failure
    [Fact]
    public async Task Verification_cannot_downgrade_a_concurrently_confirmed_send()
    {
        var s = Create();
        var verificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Gateway.RespondAsync = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                    return (HttpStatusCode.BadGateway, "");
                verificationStarted.TrySetResult();
                await releaseVerification.Task.WaitAsync(ct);
                return (HttpStatusCode.OK, """{"messages":[]}""");
            }
            return null;
        };
        var sending = s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);
        await verificationStarted.Task.WaitAsync(Ct);

        await s.Worker.RelayWithRetryAsync(
            new MessageDto(TeamsId, Chat, "8:me", "Me", "RichText/Html", "<p>hello</p>", 1,
                DateTimeOffset.FromUnixTimeSeconds(1729834597), long.Parse(TeamsId), ClientMessageId: ClientMessageId),
            new Dictionary<string, string> { [Chat] = "C1" }, null, Ct);
        releaseVerification.SetResult();
        await sending;

        Assert.DoesNotContain("warning", Reactions(s, "reactions.add"));
        Assert.True(Responses(s)[^1].GetProperty("delete_original").GetBoolean());
        Assert.NotNull(s.Links.Lookup(TeamsId));
    }

    // The outcome was unknown last time and the lookup found nothing, so it got ⚠️; by the time Retry is pressed it has shown up in the chat: mark it as sent and don't send again (Teams doesn't deduplicate)
    [Fact]
    public async Task Retry_after_a_warning_finds_a_late_send_instead_of_sending_again()
    {
        var s = Create(message: Message(reactions: """[{"name":"warning","users":["UBOT"],"count":1}]"""));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""
            {"messages":[{"id":"{{TeamsId}}","conversationId":"{{Chat}}","clientMessageId":"{{ClientMessageId}}","sequenceId":1,"time":"2026-10-29T00:00:00Z"}]}
            """);

        await s.Sender.OnActionAsync(Click("retry", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Contains("outbox_tray", Reactions(s, "reactions.add"));
        Assert.Contains("already sent", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Slack can't be read for a moment, which doesn't mean "it was deleted": send nothing and offer Retry
    [Fact]
    public async Task Slack_read_failure_offers_a_retry_instead_of_saying_the_message_is_gone()
    {
        var s = Create();
        var read = s.Slack.Respond!;
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) && uri.Query.Contains($"oldest={Ts}", StringComparison.Ordinal)
            ? """{"ok":false,"error":"internal_error"}"""
            : read(uri);

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        var last = Responses(s)[^1];
        Assert.Contains("Reading the message from Slack failed", last.GetProperty("blocks")[0].GetProperty("text").GetProperty("text").GetString());
        Assert.Equal("retry", last.GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // The interim message while sending has Check again: if the relay restarts halfway, the user still has a way on (it looks first and then sends)
    [Fact]
    public async Task Sending_notice_offers_a_check_again_button()
    {
        var s = Create();

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        var sending = Responses(s).Single(r => r.TryGetProperty("text", out var text) && text.GetString() == "Sending to Teams…");
        var button = sending.GetProperty("blocks")[1].GetProperty("elements")[0];
        Assert.Equal(("retry", "Check again"), (button.GetProperty("action_id").GetString(), button.GetProperty("text").GetProperty("text").GetString()));
    }

    // The push back may come before the API's response: it has to be recognized as our own by then, or Slack gets an extra message
    [Fact]
    public async Task Echo_that_arrives_before_the_response_is_not_reposted()
    {
        var s = Create();
        s.Gateway.RespondAsync = async (request, ct) =>
        {
            if (request.Method != HttpMethod.Post)
                return null;
            await s.Worker.RelayWithRetryAsync(
                new MessageDto(TeamsId, Chat, "8:me", "Me", "RichText/Html", "<p>hello</p>", 1,
                    DateTimeOffset.FromUnixTimeSeconds(1729834597), long.Parse(TeamsId), ClientMessageId: ClientMessageId),
                new Dictionary<string, string> { [Chat] = "C1" }, null, ct);
            return null;
        };

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "chat.postMessage");
    }

    // Send is pressed twice quickly: both read the message before ⏳ is added, so the emoji alone can't stop the second, and Teams would get two
    [Fact]
    public async Task Double_click_sends_once()
    {
        var s = Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Slack.BeforeRespondAsync = (method, _, ct) => method == "conversations.history" ? release.Task.WaitAsync(ct) : Task.CompletedTask;

        var clicks = Enumerable.Range(0, 2).Select(_ => s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct)).ToList();
        release.SetResult();
        await Task.WhenAll(clicks);

        Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
    }

    // Sent in a thread: pushed back (delivered), but changing the emoji failed, and the sending side's lookup finds nothing: don't mark it as failed or say it can be sent again
    [Fact]
    public async Task Delivered_thread_send_is_not_marked_failed_when_its_emoji_failed()
    {
        var s = Create();
        var verificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Gateway.RespondAsync = async (request, ct) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                return null;
            if (request.Method == HttpMethod.Post)
                return (HttpStatusCode.BadGateway, "");
            verificationStarted.TrySetResult();
            await releaseVerification.Task.WaitAsync(ct);
            return (HttpStatusCode.OK, """{"messages":[]}""");
        };
        s.Slack.RespondToBody = (method, body) =>
            method == "reactions.add" && body.GetProperty("name").GetString() == "outbox_tray" ? """{"ok":false,"error":"internal_error"}""" : null;

        var sending = s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|{ThreadTs}"), Ct);
        await verificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await s.Worker.RelayWithRetryAsync(
            new MessageDto(TeamsId, Chat, "8:me", "Me", "RichText/Html", "<p>hello</p>", 1,
                DateTimeOffset.FromUnixTimeSeconds(1729834597), long.Parse(TeamsId), ClientMessageId: ClientMessageId),
            new Dictionary<string, string> { [Chat] = "C1" }, null, Ct);
        releaseVerification.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.DoesNotContain("warning", Reactions(s, "reactions.add"));
        Assert.Contains("Sent to Teams", Responses(s)[^1].GetProperty("text").GetString());
    }

    // While the push back is changing to the sent emoji (holding the lock), the sending side's empty lookup gets to marking it as failed: it has to wait for that, see that it is confirmed, and stop
    [Fact]
    public async Task Failure_marking_waits_for_an_in_flight_confirmation()
    {
        var s = Create();
        var verificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Gateway.RespondAsync = async (request, ct) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
                return null;
            if (request.Method == HttpMethod.Post)
                return (HttpStatusCode.BadGateway, "");
            verificationStarted.TrySetResult();
            await releaseVerification.Task.WaitAsync(ct);
            return (HttpStatusCode.OK, """{"messages":[]}""");
        };
        s.Slack.BeforeRespondAsync = async (method, body, ct) =>
        {
            if (method == "reactions.add" && body.GetProperty("name").GetString() == "outbox_tray")
            {
                confirming.TrySetResult();
                await releaseConfirm.Task.WaitAsync(ct);
            }
        };

        var sending = s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);
        await verificationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var echo = s.Worker.RelayWithRetryAsync(
            new MessageDto(TeamsId, Chat, "8:me", "Me", "RichText/Html", "<p>hello</p>", 1,
                DateTimeOffset.FromUnixTimeSeconds(1729834597), long.Parse(TeamsId), ClientMessageId: ClientMessageId),
            new Dictionary<string, string> { [Chat] = "C1" }, null, Ct);
        await confirming.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        releaseVerification.SetResult();
        // Lets the sending side get to marking it as failed and wait for the lock. If it doesn't get there in time the test doesn't fail wrongly, it just misses the race this once (a mutation that removes the lock really is caught)
        await Task.Delay(200, Ct);
        releaseConfirm.SetResult();
        await Task.WhenAll(sending, echo).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.DoesNotContain("warning", Reactions(s, "reactions.add"));
        Assert.True(Responses(s)[^1].GetProperty("delete_original").GetBoolean());
        Assert.NotNull(s.Links.Lookup(TeamsId));
    }

    // Delivered, but changing the emoji failed: always answer, and without Retry (the message is in Teams, and Teams doesn't deduplicate)
    [Fact]
    public async Task Sent_message_is_reported_even_when_its_status_emoji_fails()
    {
        var s = Create();
        s.Slack.RespondToBody = (method, body) =>
            method == "reactions.add" && body.GetProperty("name").GetString() == "outbox_tray" ? """{"ok":false,"error":"internal_error"}""" : null;

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Single(s.Gateway.Requests, r => r.Method == "POST");
        var last = Responses(s)[^1];
        Assert.Contains("Sent to Teams", last.GetProperty("text").GetString());
        Assert.False(last.TryGetProperty("blocks", out _));
    }

    // The gateway refuses and ⚠️ can't be added either: still offer Retry, don't stay at "Sending…"
    [Fact]
    public async Task Refused_send_offers_a_retry_even_when_the_warning_emoji_fails()
    {
        var s = Create();
        s.Gateway.Responses[$"POST /v1/chats/{Chat}/messages"] = (HttpStatusCode.BadRequest, """{"error":"nope"}""");
        s.Slack.RespondToBody = (method, body) =>
            method == "reactions.add" && body.GetProperty("name").GetString() == "warning" ? """{"ok":false,"error":"internal_error"}""" : null;

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.Equal("retry", Responses(s)[^1].GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // ⏳ can't be added: send nothing and offer Retry
    [Fact]
    public async Task Failure_to_mark_sending_sends_nothing_and_offers_a_retry()
    {
        var s = Create();
        s.Slack.RespondToBody = (method, body) =>
            method == "reactions.add" && body.GetProperty("name").GetString() == "hourglass_flowing_sand" ? """{"ok":false,"error":"internal_error"}""" : null;

        await s.Sender.OnActionAsync(Click("send", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "POST");
        Assert.Equal("retry", Responses(s)[^1].GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // Cancel: the confirmation goes away and nothing is sent
    [Fact]
    public async Task Cancel_removes_the_confirmation()
    {
        var s = Create();

        await s.Sender.OnActionAsync(Click("cancel", $"C1|{Ts}|"), Ct);

        Assert.Empty(s.Gateway.Requests);
        Assert.True(Assert.Single(Responses(s)).GetProperty("delete_original").GetBoolean());
    }

    // Socket Mode sends the same event again when it isn't acked in time: only one confirmation
    [Fact]
    public async Task Redelivered_event_is_handled_once()
    {
        var s = Create();
        var envelope = SlackSocketMode.Parse("""
            {"envelope_id":"e1","type":"events_api","payload":{"type":"event_callback","event_id":"Ev1",
              "event":{"type":"app_mention","user":"UME","text":"<@UBOT> hello","ts":"1729834567.123456","channel":"C1"}}}
            """u8)!;

        await s.Sender.HandleAsync(envelope, Ct);
        await s.Sender.HandleAsync(envelope with { RetryAttempt = 1 }, Ct);

        Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral");
    }

    private static BlockActionsPayload Click(string action, string value, string user = "UME") =>
        new("block_actions", new SlackIdRef(user), new SlackIdRef("C1"), ResponseUrl, [new BlockAction(action, value)]);

    private static string Message(string ts = Ts, string? reactions = null) => $$"""
        {"ts":"{{ts}}","user":"UME","text":"<@UBOT> hello"{{(reactions is null ? "" : $",\"reactions\":{reactions}")}},
         "blocks":[{"type":"rich_text","elements":[{"type":"rich_text_section","elements":[{"type":"user","user_id":"UBOT"},{"type":"text","text":" hello"}]}]}]}
        """;

    // Makes the thread's parent a message we sent from Slack: written by a person, with the bot's 📤 and no metadata
    private static void UseSentParent(Setup s)
    {
        var read = s.Slack.Respond!;
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) && uri.Query.Contains($"oldest={ThreadTs}", StringComparison.Ordinal)
            ? $$"""{"ok":true,"messages":[{"ts":"{{ThreadTs}}","user":"UME","text":"<@UBOT> earlier","reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}]}"""
            : read(uri);
    }

    private static string[] Reactions(Setup s, string method) =>
        s.Slack.Requests.Where(r => r.Method == method).Select(r => r.Body.GetProperty("name").GetString()!).ToArray();

    private static List<JsonElement> Responses(Setup s) => s.Slack.Requests.Where(r => r.Method == "respond").Select(r => r.Body).ToList();

    private sealed record Setup(SlackSender Sender, RecordingSlack Slack, FakeGateway Gateway, MessageLinks Links, RelayWorker Worker);

    private static Setup Create(Action<RelayOptions.SlackSettings>? configure = null, string? message = null)
    {
        var slack = new RecordingSlack();
        slack.Responses["auth.test"] = """{"ok":true,"user_id":"UBOT"}""";
        message ??= Message();
        var replyMessage = Message().Replace("\"user\":\"UME\"", $"\"user\":\"UME\",\"thread_ts\":\"{ThreadTs}\"", StringComparison.Ordinal);
        slack.Respond = uri =>
        {
            var query = uri.Query;
            if (uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) && query.Contains($"oldest={ThreadTs}", StringComparison.Ordinal))
                return $$$$"""
                    {"ok":true,"messages":[{"ts":"{{{{ThreadTs}}}}","bot_id":"B1","text":"*Bob*:\nhi",
                      "metadata":{"event_type":"teams_relay","event_payload":{"teams_id":"1793210000000","version":1793210000000,"chat":"{{{{Chat}}}}"}}}]}
                    """;
            if (uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal))
                return $$"""{"ok":true,"messages":[{{message}}]}""";
            if (uri.AbsolutePath.EndsWith("conversations.replies", StringComparison.Ordinal))
                return $$"""{"ok":true,"messages":[{"ts":"{{ThreadTs}}","bot_id":"B1","text":"parent"},{{replyMessage}}]}""";
            return null;
        };

        var gateway = new FakeGateway();
        gateway.Responses["GET /v1/chats"] = (HttpStatusCode.OK, $$"""[{"id":"{{Chat}}","topic":"Team A"}]""");
        gateway.Responses[$"POST /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, $$"""{"clientMessageId":"{{ClientMessageId}}","messageId":"{{TeamsId}}"}""");

        var options = new RelayOptions
        {
            Slack =
            {
                BotToken = "xoxb-1",
                AppToken = "xapp-1",
                Senders = { "UME" },
                Routes = { new RelayOptions.ChannelRoute { Chat = Chat, Channel = "C1" } },
            },
        };
        configure?.Invoke(options.Slack);
        var links = new MessageLinks();
        var tracker = RelayFakes.Sends(slack, links, options);
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            RelayFakes.Slack(slack),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            tracker,
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(options),
            NullLogger<RelayWorker>.Instance);
        var sender = new SlackSender(
            RelayFakes.Slack(slack),
            new GatewaySendClient(RelayFakes.Gateway(gateway), NullLogger<GatewaySendClient>.Instance),
            new GatewayStatusClient(RelayFakes.Gateway(gateway), NullLogger<GatewayStatusClient>.Instance),
            tracker,
            RelayFakes.Bot(slack),
            Options.Create(options),
            NullLogger<SlackSender>.Instance)
        {
            VerifyDelay = TimeSpan.Zero,
        };
        return new Setup(sender, slack, gateway, links, worker);
    }
}
