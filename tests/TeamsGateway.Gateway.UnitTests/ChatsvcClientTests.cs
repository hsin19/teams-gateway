using System.Text.Json;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class ChatsvcClientTests
{
    [Fact]
    public void ParseMessage_reads_client_message_id()
    {
        // The clientmessageid given when sending comes back unchanged, and subscribers recognize their own message by it
        var resource = JsonDocument.Parse("""{"id": "1793220563903", "clientmessageid": "1729834567123456", "messagetype": "Text"}""").RootElement;

        Assert.Equal("1729834567123456", ChatsvcClient.ParseMessage(resource, "19:abc@thread.v2")!.ClientMessageId);
    }

    [Theory]
    [InlineData("""{"OriginalArrivalTime":1793220563903}""", null, "1793220563903")]
    [InlineData("", "https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:a@thread.v2/messages/1793220563903", "1793220563903")]
    [InlineData("{}", null, null)]
    [InlineData("", "https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:a@thread.v2/messages", null)]
    public void SentMessageId_reads_arrival_time_or_location(string body, string? location, string? expected)
    {
        // The body of a 201 has OriginalArrivalTime (= the new message's Teams id), and Location ends with it too
        Assert.Equal(expected, ChatsvcClient.SentMessageId(body, location is null ? null : new Uri(location)));
    }

    [Fact]
    public void ParseMessage_reads_push_resource()
    {
        // A resource pushed by Trouter: sequenceId is a number, from is a URL, and the time has an offset
        var resource = JsonDocument.Parse("""
            {
              "id": "1792527319389",
              "content": "hello",
              "from": "https://notifications.skype.net/v1/users/ME/contacts/8:live:testuser",
              "imdisplayname": "teams-gateway",
              "messagetype": "Text",
              "sequenceId": 6,
              "composetime": "2026-10-20T20:15:19.389+00:00",
              "to": "19:abc@thread.v2"
            }
            """).RootElement;

        var msg = ChatsvcClient.ParseMessage(resource, "19:abc@thread.v2");

        Assert.NotNull(msg);
        Assert.Equal("1792527319389", msg!.Id);
        Assert.Equal("8:live:testuser", msg.From);     // the MRI, taken from the URL
        Assert.Equal("teams-gateway", msg.FromName);
        Assert.Equal("Text", msg.Type);
        Assert.Equal(6, msg.SequenceId);              // a number has to be readable too (it used to come out as 0)
        Assert.Equal("hello", msg.Content);
    }

    // A message with only files: content is empty and the files are in properties.files (a stringified JSON array). The contents are made up
    [Fact]
    public void ParseMessage_reads_file_attachments()
    {
        var files = JsonSerializer.Serialize(new object[]
        {
            new
            {
                fileName = "photo.jpg", fileType = "jpg",
                fileInfo = new { shareUrl = "https://1drv.ms/i/c/x/abc" },
                filePreview = new { previewUrl = "https://us-api.asm.skype.com/v1/objects/0-ea-d7-abc/views/imgo" },
            },
            new { fileName = "report.pdf", fileType = "pdf", fileInfo = new { shareUrl = "https://1drv.ms/b/c/x/def" } },
        });
        var resource = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            id = "1792641131222",
            content = "",
            messagetype = "RichText/Html",
            properties = new { files },
        })).RootElement;

        var msg = ChatsvcClient.ParseMessage(resource, "19:abc@thread.v2");

        Assert.NotNull(msg?.Attachments);
        Assert.Equal(
            [
                new AttachmentDto("photo.jpg", "jpg", "https://us-api.asm.skype.com/v1/objects/0-ea-d7-abc/views/imgo", "https://1drv.ms/i/c/x/abc"),
                new AttachmentDto("report.pdf", "pdf", null, "https://1drv.ms/b/c/x/def"),
            ],
            msg.Attachments);
        Assert.Equal(msg.Attachments, ChatsvcClient.ParseAttachments(resource.GetRawText())); // the same when read back from RawJson in the DB
    }

    // When an image is only in OneDrive and the media service has no preview, Teams gives an empty previewUrl: treat it as none, or it would be fetched as an image
    [Fact]
    public void ParseAttachments_treats_empty_urls_as_missing()
    {
        var files = JsonSerializer.Serialize(new object[]
        {
            new { fileName = "pasted-image.png", fileType = "png", fileInfo = new { shareUrl = "" }, filePreview = new { previewUrl = "" } },
        });
        var raw = JsonSerializer.Serialize(new { id = "1792641131222", content = "", properties = new { files } });

        Assert.Equal([new AttachmentDto("pasted-image.png", "png", null, null)], ChatsvcClient.ParseAttachments(raw));
    }

    [Fact]
    public void ParseMessage_without_files_has_no_attachments()
    {
        var resource = JsonDocument.Parse("""{"id":"1","content":"hi","properties":{"files":"[]"}}""").RootElement;
        Assert.Null(ChatsvcClient.ParseMessage(resource, "19:abc@thread.v2")!.Attachments);
    }

    // In real data edittime / deletetime is mostly a number (a millisecond timestamp) and sometimes a string; both have to be recognized
    [Theory]
    [InlineData("""{"id":"100","version":300,"properties":{"edittime":1792656539873}}""", true, false)]
    [InlineData("""{"id":"100","version":"300","properties":{"edittime":"1792656539873"}}""", true, false)]
    [InlineData("""{"id":"100","version":300,"content":"","properties":{"deletetime":1792656539873}}""", false, true)]
    // Someone reacts: version goes up but there is no edittime, so it is not an edit
    [InlineData("""{"id":"100","version":200,"properties":{"emotions":[{"key":"1f440_eyes","users":[]}]}}""", false, false)]
    [InlineData("""{"id":"100","version":100}""", false, false)]
    public void ParseMessage_detects_edits_and_deletes_by_timestamps(string json, bool edited, bool deleted)
    {
        var msg = ChatsvcClient.ParseMessage(JsonDocument.Parse(json).RootElement, "19:abc@thread.v2")!;
        Assert.Equal((edited, deleted), (msg.Edited, msg.Deleted));
    }

    // emotions is an array, sometimes stringified JSON; a reaction nobody has doesn't count
    [Theory]
    [InlineData("""{"properties":{"emotions":[{"key":"heart","users":[{"mri":"8:a","time":1792640000000},{"mri":"8:b","time":"1792640000500"}]},{"key":"like","users":[]}]}}""")]
    [InlineData("""{"properties":{"emotions":"[{\"key\":\"heart\",\"users\":[{\"mri\":\"8:a\",\"time\":1792640000000},{\"mri\":\"8:b\",\"time\":1792640000500}]}]"}}""")]
    public void ParseReactions_reads_who_reacted_with_what(string json)
    {
        var reactions = ChatsvcClient.ParseReactions(json);

        var heart = Assert.Single(reactions);
        Assert.Equal("heart", heart.Key);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1792640000500), heart.Value["8:b"]);
        Assert.Equal(["8:a", "8:b"], heart.Value.Keys.Order());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"properties":{}}""")]
    [InlineData("not json")]
    public void ParseReactions_empty_without_emotions(string json) => Assert.Empty(ChatsvcClient.ParseReactions(json));

    [Fact]
    public void ParseMessage_returns_null_without_id()
    {
        var resource = JsonDocument.Parse("""{"content":"x"}""").RootElement;
        Assert.Null(ChatsvcClient.ParseMessage(resource, "19:abc@thread.v2"));
    }

    [Theory]
    [InlineData("19:abc@thread.v2")]
    [InlineData("19:xyz@thread.skype")]
    [InlineData("something@thread.v2")]
    public void IsThreadId_true_for_ids(string spec) => Assert.True(ChatsvcClient.IsThreadId(spec));

    [Theory]
    [InlineData("General Chat")]
    [InlineData("teams-gateway test")]
    public void IsThreadId_false_for_names(string spec) => Assert.False(ChatsvcClient.IsThreadId(spec));

    // The cursor is sent out as is together with the skypetoken: only the same chat's messages endpoint on a Teams / Skype host will do
    [Theory]
    [InlineData("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages?startTime=1&syncState=x", true)]
    [InlineData("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19%3Aabc%40thread.v2/messages?syncState=x", true)]
    [InlineData("https://apac.ng.msg.teams.microsoft.com/v1/users/ME/conversations/19:abc@thread.v2/messages?syncState=x", true)]
    [InlineData("https://attacker.example/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    [InlineData("https://teams.live.com.attacker.example/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    [InlineData("https://user@teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    [InlineData("https://teams.live.com:8443/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    [InlineData("http://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    [InlineData("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:other@thread.v2/messages", false)]
    [InlineData("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/properties", false)]
    [InlineData("/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages", false)]
    public void IsCursorFor_only_accepts_same_conversation_on_teams_hosts(string cursor, bool expected) =>
        Assert.Equal(expected, ChatsvcClient.IsCursorFor("teams.live.com", "19:abc@thread.v2", cursor));

    [Fact]
    public void MatchByName_prefers_prefix_then_contains_case_insensitive()
    {
        var chats = new List<ConversationDto>
        {
            new("19:a", "General Chat", "Chat", null),
            new("19:b", "Other Online", "Chat", null),
            new("19:c", "my team backup", "Chat", null),
        };

        Assert.Equal(["19:a"], ChatsvcClient.MatchByName(chats, "general chat").Select(c => c.Id));  // prefixes first
        Assert.Equal(["19:c"], ChatsvcClient.MatchByName(chats, "backup").Select(c => c.Id));      // then containing
        Assert.Empty(ChatsvcClient.MatchByName(chats, "nope"));
    }

    // chatsvc's topic is HTML-escaped (real data: "Infosite Problem (IT&amp;RD)").
    // Without unescaping it, a chat with & in its name can't be found by name, and is displayed as &amp;
    [Fact]
    public void ParseConversations_decodes_html_escaped_topic()
    {
        var root = JsonDocument.Parse("""
            {
              "conversations": [
                { "id": "19:a@thread.skype", "threadProperties": { "topic": "Ops (IT&amp;RD) &lt;prod&gt;" } },
                { "id": "19:b@thread.skype", "threadProperties": { "topic": "R&amp;D" } }
              ]
            }
            """).RootElement;

        var chats = ChatsvcClient.ParseConversations(root);

        Assert.Equal("Ops (IT&RD) <prod>", chats[0].Topic);
        Assert.Equal(["19:b@thread.skype"], ChatsvcClient.MatchByName(chats, "R&D").Select(c => c.Id));
    }

    // A sent message can't be taken back: "dev" has to find the group named dev, not the first one that starts with dev
    [Fact]
    public void MatchByName_exact_beats_prefix()
    {
        var chats = new List<ConversationDto>
        {
            new("19:ops", "devops-alerts", "Chat", null),
            new("19:dev", "Dev", "Chat", null),
        };

        Assert.Equal(["19:dev"], ChatsvcClient.MatchByName(chats, "dev").Select(c => c.Id));
    }

    // Several matches at the same level are ambiguous: return them all so the caller can report it, never silently pick the first
    [Fact]
    public void MatchByName_returns_all_ambiguous_hits()
    {
        var chats = new List<ConversationDto>
        {
            new("19:ops", "devops-alerts", "Chat", null),
            new("19:fe", "dev-frontend", "Chat", null),
            new("19:x", "random", "Chat", null),
        };

        var hits = ChatsvcClient.MatchByName(chats, "dev");

        Assert.Equal(["19:ops", "19:fe"], hits.Select(c => c.Id));
        Assert.Contains("devops-alerts", ChatsvcClient.Ambiguous("dev", hits));
        Assert.Contains("dev-frontend", ChatsvcClient.Ambiguous("dev", hits));
    }
}
