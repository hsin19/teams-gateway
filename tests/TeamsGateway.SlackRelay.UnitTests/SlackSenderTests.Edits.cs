using System.Net;
using System.Text;
using System.Text.Json;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>Edited or deleted in Slack after it was sent to Teams (ADR 0013): only synced after asking, with Update / Delete / Keep.</summary>
public partial class SlackSenderTests
{
    private const string SentReaction = """[{"name":"outbox_tray","users":["UBOT"],"count":1}]""";

    // Edited in Slack after sending: not synced automatically, only the author is asked whether to change the one in Teams too
    [Fact]
    public async Task Edit_of_a_sent_message_offers_to_update_teams()
    {
        var s = Create(message: Message(reactions: SentReaction));

        await s.Sender.HandleAsync(Envelope("""
            {"type":"message","subtype":"message_changed","channel":"C1","hidden":true,"ts":"1729834600.000100",
             "message":{"type":"message","user":"UME","text":"<@UBOT> fixed","ts":"1729834567.123456","edited":{"user":"UME","ts":"1729834600.000000"}},
             "previous_message":{"type":"message","user":"UME","text":"<@UBOT> hello","ts":"1729834567.123456"}}
            """), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Equal("UME", ephemeral.GetProperty("user").GetString());
        Assert.Equal(["update", "cancel"], ActionIds(ephemeral));
        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "PUT");
    }

    // Edited before Send was pressed: Send reads the newest version anyway, so don't ask
    [Fact]
    public async Task Edit_of_a_message_not_yet_sent_is_ignored()
    {
        var s = Create();

        await s.Sender.OnMessageChangedAsync(Edited(), Ct);

        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "chat.postEphemeral");
    }

    // A message_changed without edited was added by Slack itself (a link preview, say) and the content is the same; edits by someone not on the allowlist are ignored too
    [Theory]
    [InlineData(false, "UME")]
    [InlineData(true, "UOTHER")]
    public async Task Change_that_is_not_a_senders_edit_is_ignored(bool edited, string user)
    {
        var s = Create(message: Message(reactions: SentReaction));
        var evt = Edited(user);

        await s.Sender.OnMessageChangedAsync(edited ? evt : evt with { Message = evt.Message! with { Edited = null } }, Ct);

        Assert.DoesNotContain(s.Slack.Requests, r => r.Method is "chat.postEphemeral" or "conversations.history");
    }

    // Update: reads the message again and replaces the whole one in Teams (found by its clientMessageId)
    [Fact]
    public async Task Update_replaces_the_message_in_teams()
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>hello</p>"));

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);

        var put = Assert.Single(s.Gateway.Requests, r => r.Method == "PUT");
        Assert.Equal($"/v1/chats/{Chat}/messages/{TeamsId}", put.Path);
        var body = JsonDocument.Parse(put.Body).RootElement;
        Assert.Equal("<p>hello</p>", body.GetProperty("html").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("replyToId").ValueKind);
        Assert.Contains("Updated in Teams", Responses(s)[^1].GetProperty("text").GetString());
    }

    // After the edit of a top-level message goes through, Teams pushes it back: Slack already looks like that, so "Edited in Teams" isn't posted
    [Fact]
    public async Task Update_from_slack_is_not_echoed_back_as_a_teams_edit()
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>old</p>"));
        s.Links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);
        var sentHtml = JsonDocument.Parse(Assert.Single(s.Gateway.Requests, r => r.Method == "PUT").Body).RootElement.GetProperty("html").GetString();
        await s.Worker.RelayWithRetryAsync(Pushed(sentHtml + "\r\n"), new() { [Chat] = "C1" }, null, Ct);

        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "chat.postMessage");
    }

    // The quote is whatever the message in Teams quotes now, not worked out from the parent of the Slack thread (which may be deleted): an edit in Teams replaces the whole message, and without the quote it would become an ordinary one
    [Fact]
    public async Task Update_keeps_the_quote_the_teams_message_has()
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page(
            """<blockquote itemscope itemtype=\"http://schema.skype.com/Reply\" itemid=\"1793210000000\"><p itemprop=\"preview\">earlier</p></blockquote><p>hello</p>"""));

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);

        var put = Assert.Single(s.Gateway.Requests, r => r.Method == "PUT");
        Assert.Equal("1793210000000", JsonDocument.Parse(put.Body).RootElement.GetProperty("replyToId").GetString());
    }

    // Already deleted in Teams (409): retrying won't help, so just say so
    [Fact]
    public async Task Update_of_a_message_deleted_in_teams_says_so()
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>hello</p>"));
        s.Gateway.Responses[$"PUT /v1/chats/{Chat}/messages/{TeamsId}"] = (HttpStatusCode.Conflict, """{"error":"deleted"}""");

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);

        Assert.Contains("deleted in Teams", Responses(s)[^1].GetProperty("text").GetString());
    }

    // Can't be reached, 5xx: an edit is safe to send again, so offer Retry (which is still Update)
    [Fact]
    public async Task Update_failure_offers_a_retry()
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>hello</p>"));
        s.Gateway.Responses[$"PUT /v1/chats/{Chat}/messages/{TeamsId}"] = (HttpStatusCode.BadGateway, "{}");

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);

        var last = Responses(s)[^1];
        Assert.Equal("update", last.GetProperty("blocks")[1].GetProperty("elements")[0].GetProperty("action_id").GetString());
    }

    // A 404 that isn't the gateway's "no such message" (a wrong path, say), or a refused request (400): that isn't "gone from Teams", and retrying won't help
    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"replyToId must be a message in this chat that the gateway has received"}""")]
    public async Task Update_refused_by_the_gateway_is_reported_without_a_retry(HttpStatusCode status, string body)
    {
        var s = Create(message: Message(reactions: SentReaction));
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>hello</p>"));
        s.Gateway.Responses[$"PUT /v1/chats/{Chat}/messages/{TeamsId}"] = (status, body);

        await s.Sender.OnActionAsync(Click("update", $"C1|{Ts}|"), Ct);

        var last = Responses(s)[^1];
        Assert.Contains("refused", last.GetProperty("text").GetString());
        Assert.False(last.TryGetProperty("blocks", out _));
    }

    // Deleted in Slack after sending: ask whether to delete the one in Teams too
    [Fact]
    public async Task Delete_of_a_sent_message_offers_to_delete_in_teams()
    {
        var s = Create();

        await s.Sender.HandleAsync(Envelope("""
            {"type":"message","subtype":"message_deleted","channel":"C1","hidden":true,"ts":"1729834600.000100","deleted_ts":"1729834567.123456",
             "previous_message":{"type":"message","user":"UME","text":"<@UBOT> hello","ts":"1729834567.123456",
               "reactions":[{"name":"outbox_tray","users":["UBOT"],"count":1}]}}
            """), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Equal(["delete", "cancel"], ActionIds(ephemeral));
        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "DELETE");
    }

    // A top-level message with replies is deleted: Slack sends message_changed with a tombstone as the new version, which counts as a deletion too; what it sends on later activity in that thread (with a tombstone as the old version as well) isn't asked about again
    [Fact]
    public async Task Deleted_thread_parent_counts_as_a_delete_once()
    {
        var s = Create();
        var tombstone = new HistoryMessage(Ts, "This message was deleted.", null, User: "USLACKBOT", Subtype: "tombstone");

        await s.Sender.OnMessageChangedAsync(new SlackEvent("message", null, null, "1729834600.000100", "C1", Subtype: "message_changed",
            Message: tombstone,
            PreviousMessage: new HistoryMessage(Ts, "<@UBOT> hello", null, User: "UME", Reactions: [new SlackReaction("outbox_tray", ["UBOT"], 1)])), Ct);
        await s.Sender.OnMessageChangedAsync(new SlackEvent("message", null, null, "1729834700.000100", "C1", Subtype: "message_changed",
            Message: tombstone, PreviousMessage: tombstone with { User = "UME" }), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Equal(["delete", "cancel"], ActionIds(ephemeral));
    }

    // The deletion event has no reactions: for one that starts with @bot, look in Teams once, and ask only if it was sent
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_without_reactions_is_checked_in_teams_first(bool inTeams)
    {
        var s = Create();
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, inTeams ? Page("<p>hello</p>") : """{"messages":[]}""");

        await s.Sender.OnMessageChangedAsync(new SlackEvent("message", null, null, "1729834600.000100", "C1", Subtype: "message_deleted",
            PreviousMessage: new HistoryMessage(Ts, "<@UBOT> hello", null, User: "UME"), DeletedTs: Ts), Ct);

        Assert.Equal(inTeams ? 1 : 0, s.Slack.Requests.Count(r => r.Method == "chat.postEphemeral"));
    }

    // One sent in a thread is deleted: the confirmation goes in that thread too
    [Fact]
    public async Task Deleted_thread_send_is_asked_about_in_its_thread()
    {
        var s = Create();

        await s.Sender.OnMessageChangedAsync(new SlackEvent("message", null, null, "1729834600.000100", "C1", Subtype: "message_deleted",
            PreviousMessage: new HistoryMessage(Ts, "<@UBOT> hello", null, User: "UME", ThreadTs: ThreadTs, Reactions: [new SlackReaction("outbox_tray", ["UBOT"], 1)]),
            DeletedTs: Ts), Ct);

        var ephemeral = Assert.Single(s.Slack.Requests, r => r.Method == "chat.postEphemeral").Body;
        Assert.Equal(ThreadTs, ephemeral.GetProperty("thread_ts").GetString());
    }

    // Delete: deletes the one in Teams; the deletion that is pushed back doesn't post "Deleted in Teams" (the one in Slack is deleted as well)
    [Fact]
    public async Task Delete_removes_the_message_from_teams()
    {
        var s = Create();
        var read = s.Slack.Respond!;
        s.Slack.Respond = uri => uri.AbsolutePath.EndsWith("conversations.history", StringComparison.Ordinal) && uri.Query.Contains($"oldest={Ts}", StringComparison.Ordinal)
            ? """{"ok":true,"messages":[]}"""
            : read(uri);
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, Page("<p>hello</p>"));
        s.Links.Remember(TeamsId, "C1", Ts, "", null, chat: Chat, byBot: false);

        await s.Sender.OnActionAsync(Click("delete", $"C1|{Ts}|"), Ct);
        await s.Worker.RelayWithRetryAsync(Pushed("", deleted: true), new() { [Chat] = "C1" }, null, Ct);

        var delete = Assert.Single(s.Gateway.Requests, r => r.Method == "DELETE");
        Assert.Equal($"/v1/chats/{Chat}/messages/{TeamsId}", delete.Path);
        Assert.Contains("Deleted in Teams", Responses(s)[^1].GetProperty("text").GetString());
        Assert.DoesNotContain(s.Slack.Requests, r => r.Method == "chat.postMessage");
    }

    // Already gone from Teams: nothing to do
    [Fact]
    public async Task Delete_of_a_message_missing_from_teams_says_so()
    {
        var s = Create();
        s.Gateway.Responses[$"GET /v1/chats/{Chat}/messages"] = (HttpStatusCode.OK, """{"messages":[]}""");

        await s.Sender.OnActionAsync(Click("delete", $"C1|{Ts}|"), Ct);

        Assert.DoesNotContain(s.Gateway.Requests, r => r.Method == "DELETE");
        Assert.Contains("nothing to delete", Responses(s)[^1].GetProperty("text").GetString());
    }

    private static SlackEvent Edited(string user = "UME") =>
        new("message", null, null, "1729834600.000100", "C1", Subtype: "message_changed",
            Message: new HistoryMessage(Ts, "<@UBOT> fixed", null, User: user, Edited: new SlackEdited(user, "1729834600.000000")),
            PreviousMessage: new HistoryMessage(Ts, "<@UBOT> hello", null, User: user));

    private static SocketEnvelope Envelope(string evt) =>
        SlackSocketMode.Parse(Encoding.UTF8.GetBytes(
            $$$"""{"envelope_id":"e1","type":"events_api","payload":{"type":"event_callback","event_id":"Ev1","event":{{{evt}}}}}"""))!;

    private static string[] ActionIds(JsonElement ephemeral) =>
        ephemeral.GetProperty("blocks")[1].GetProperty("elements").EnumerateArray().Select(e => e.GetProperty("action_id").GetString()!).ToArray();

    /// <summary>A page read back from the gateway: the message sent from Slack (its Teams id and clientMessageId match) with <paramref name="contentJson"/> as its content (already escaped for a JSON string).</summary>
    private static string Page(string contentJson) => $$"""
        {"messages":[{"id":"{{TeamsId}}","conversationId":"{{Chat}}","from":"8:me","fromName":"Me","type":"RichText/Html","content":"{{contentJson}}",
          "sequenceId":1,"time":"2026-10-29T00:00:00Z","version":{{TeamsId}},"clientMessageId":"{{ClientMessageId}}"}]}
        """;

    /// <summary>The message Teams pushes back after an edit / deletion.</summary>
    private static TeamsGateway.Contracts.MessageDto Pushed(string? content, bool deleted = false) =>
        new(TeamsId, Chat, "8:me", "Me", "RichText/Html", content, 1, DateTimeOffset.FromUnixTimeSeconds(1729834567 + 30),
            1793220599999, Edited: !deleted, Deleted: deleted, ClientMessageId: ClientMessageId);
}
