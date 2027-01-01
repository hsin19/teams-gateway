using ModelContextProtocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Mcp;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class McpTextTests
{
    private static readonly TimeZoneInfo Taipei = McpText.ParseZone("+08:00");
    private static readonly DateTimeOffset At = new(2026, 1, 1, 23, 30, 0, TimeSpan.Zero); // 7:30 in the morning at +08:00

    private static MessageDto Msg(string content, string type = "RichText/Html", bool edited = false, bool deleted = false,
        IReadOnlyList<AttachmentDto>? attachments = null, DateTimeOffset? at = null) =>
        new("1767310200000", "19:abc@thread.v2", "8:live:grandma", "Grandma", type, content, 1, at ?? At, 1767310200000, edited, deleted, attachments);

    // Quoted reply: the author's current name, looked up by MRI (the one in the HTML may be old), then the decoded quote in quotation marks, then this message's own content
    [Fact]
    public void Line_renders_reply_quote_then_own_text()
    {
        var content = """
            <blockquote itemscope="" itemtype="http://schema.skype.com/Reply" itemid="1767306600000">
            <strong itemprop="mri" itemid="8:live:uncle">Old Name</strong><span itemprop="time" itemid="1767306600000"></span>
            <p itemprop="preview">Don&#39;t forget your umbrella &amp; jacket</p>
            </blockquote>
            <p><strong>Thanks for the reminder!</strong></p>
            """;

        var line = McpText.Line(Msg(content), Taipei, mri => mri == "8:live:uncle" ? "Uncle Bob" : null);

        Assert.Equal("2026-01-02 07:30:00 Grandma: [re Uncle Bob: \"Don't forget your umbrella & jacket\"] Thanks for the reminder!", line);
    }

    // Without a name from the lookup, the HTML's is used; a long quote is cut short
    [Fact]
    public void Long_quote_is_truncated_and_falls_back_to_html_author()
    {
        var preview = new string('x', 80);
        var content = $"""<blockquote itemtype="http://schema.skype.com/Reply" itemid="1"><strong itemprop="mri" itemid="8:live:mei">Mei</strong><p itemprop="preview">{preview}</p></blockquote><p>ok</p>""";

        var body = McpText.Body(Msg(content));

        Assert.Equal($"[re Mei: \"{new string('x', 60)}…\"] ok", body);
    }

    // An edit of a quoted reply has to carry the quote along. Each Teams client orders the attributes its own way, and the preview may still contain tags
    [Theory]
    [InlineData("""itemscope="" itemtype="http://schema.skype.com/Reply" itemid="1767306600000" """)]
    [InlineData("""itemid="1767306600000" itemscope="" itemtype="http://schema.skype.com/Reply" """)]
    public void Quote_is_recovered_from_a_reply(string attributes)
    {
        var content = $"""
            <blockquote {attributes}><strong itemprop="mri" itemid="8:live:mei">Mei</strong><p itemprop="preview">bring <b>two</b> umbrellas</p></blockquote><p>ok</p>
            """;

        Assert.Equal(new QuotedMessage("1767306600000", "8:live:mei", "Mei", "bring two umbrellas"), TeamsMessageText.QuoteOf(Msg(content)));
    }

    [Theory]
    [InlineData("<p>ok</p>")]
    [InlineData("""<blockquote><strong itemprop="mri" itemid="8:live:mei">Mei</strong></blockquote><p>ok</p>""")] // a quote typed by hand, not a reply
    public void Message_that_is_not_a_reply_has_no_quote(string content) => Assert.Null(TeamsMessageText.QuoteOf(Msg(content)));

    [Fact]
    public void Quote_preview_is_not_cut_in_the_middle_of_an_emoji()
    {
        var preview = TeamsMessageText.QuotePreview(Msg($"<p>{new string('x', 119)}😀 and more</p>"));

        Assert.Equal(new string('x', 119) + "…", preview);
    }

    // Paragraphs → line breaks, with later lines indented by two; @mentions, the alt of emoji images and HTML entities all become readable text
    [Fact]
    public void Multiline_text_with_mentions_and_emoji_is_indented()
    {
        var content = """
            <p>Good morning <span itemscope="" itemtype="http://schema.skype.com/Mention" itemid="0">Ming</span>&nbsp;have you eaten?</p>
            <p>Stay happy &amp; healthy <img itemscope="" itemtype="http://schema.skype.com/Emoji" alt="🌸" src="https://statics.teams.cdn.live.net/x/flower.png"></p>
            """;

        var line = McpText.Line(Msg(content), Taipei);

        Assert.Equal("2026-01-02 07:30:00 Grandma: Good morning @Ming have you eaten?\n  Stay happy & healthy 🌸", line);
    }

    // Images: our own Teams media images and image attachments are counted (those in a quote or outside Teams media aren't); other attachments are listed by file name
    [Fact]
    public void Images_and_files_become_markers_with_message_id()
    {
        var content = """
            <blockquote itemtype="http://schema.skype.com/Reply" itemid="1"><p itemprop="preview"><img src="https://us-api.asm.skype.com/v1/objects/0-quoted/views/imgo"></p></blockquote>
            <p><img src="https://us-api.asm.skype.com/v1/objects/0-a/views/imgo" itemtype="http://schema.skype.com/AMSImage"><img src="https://example.com/x.png"></p>
            <p>Good morning pictures for everyone</p>
            """;
        AttachmentDto[] attachments =
        [
            new("good-morning.jpg", "jpg", "https://us-api.asm.skype.com/v1/objects/0-b/views/imgo", "https://1drv.ms/i/c/x/abc"),
            new("recipe.pdf", "pdf", "", "https://1drv.ms/b/c/x/def"), // a non-image has an empty preview image
        ];
        var msg = Msg(content, attachments: attachments);

        Assert.Equal(
            ["https://us-api.asm.skype.com/v1/objects/0-a/views/imgo", "https://us-api.asm.skype.com/v1/objects/0-b/views/imgo"],
            McpText.ImageUrls(msg));
        // The quote has only images, with neither author nor text: don't leave an empty [re]
        Assert.Equal("[2 images #1767310200000] [file: recipe.pdf #1767310200000] Good morning pictures for everyone", McpText.Body(msg));
    }

    // An attached image that is only in OneDrive (no preview image) counts as an image if it has a 1drv.ms share link, since get_attachments can fetch it through /v1/media;
    // with any other share link it can't be fetched, so it is still listed as a file
    [Fact]
    public void OneDrive_only_image_counts_as_an_image()
    {
        AttachmentDto[] attachments =
        [
            new("pasted-image.png", "png", null, "https://1drv.ms/i/c/x/abc"),
            new("other.png", "png", "", "https://example.com/other.png"),
        ];
        var msg = Msg("", attachments: attachments);

        Assert.Equal(["https://1drv.ms/i/c/x/abc"], McpText.ImageUrls(msg));
        Assert.Equal("[image #1767310200000] [file: other.png #1767310200000]", McpText.Body(msg));
    }

    // Only a file, no text
    [Fact]
    public void Attachment_only_message_has_just_the_marker()
    {
        var msg = Msg("", attachments: [new("trip-plan.pdf", "pdf", "", "https://1drv.ms/b/c/x/def")]);

        Assert.Equal("2026-01-02 07:30:00 Grandma: [file: trip-plan.pdf #1767310200000]", McpText.Line(msg, Taipei));
    }

    [Fact]
    public void Edited_and_deleted_are_flagged()
    {
        Assert.Equal("2026-01-02 07:30:00 Grandma (edited): fixed", McpText.Line(Msg("<p>fixed</p>", edited: true), Taipei));
        Assert.Equal("2026-01-02 07:30:00 Grandma: (deleted)", McpText.Line(Msg("", deleted: true), Taipei));
    }

    // A plain text message isn't HTML: angle brackets stay as they are
    [Fact]
    public void Plain_text_message_is_not_parsed_as_html()
    {
        Assert.Equal("love you all <3", McpText.Body(Msg("love you all <3", type: "Text")));
    }

    // The header gives the chat and time zone; when there are older messages in the range, the last line gives the until for the next call (with milliseconds, so none in the same second is missed)
    [Fact]
    public void Transcript_has_header_and_more_cursor()
    {
        var older = Msg("<p>morning</p>", at: new DateTimeOffset(2026, 1, 1, 22, 0, 0, 123, TimeSpan.Zero));
        var window = new MessageWindow([older, Msg("<p>good morning everyone</p>")], More: true);

        var text = McpText.Transcript("19:abc@thread.v2", window, Taipei);

        Assert.Equal(
            """
            # 19:abc@thread.v2 | 2 messages | times in UTC+08:00
            2026-01-02 06:00:00 Grandma: morning
            2026-01-02 07:30:00 Grandma: good morning everyone
            # more: until=2026-01-02T06:00:00.123+08:00

            """.ReplaceLineEndings("\n"),
            text);
    }

    [Fact]
    public void Transcript_without_more_has_no_cursor()
    {
        var text = McpText.Transcript("19:abc@thread.v2", new MessageWindow([Msg("<p>good morning</p>")], More: false), TimeZoneInfo.Utc);

        Assert.Equal("# 19:abc@thread.v2 | 1 messages | times in UTC\n2026-01-01 23:30:00 Grandma: good morning\n", text);
    }

    [Fact]
    public void Chats_are_listed_by_latest_activity()
    {
        ConversationDto[] chats =
        [
            new("19:classmates@thread.v2", "Class Reunion", "Chat", At.AddDays(-1)),
            new("19:family@thread.v2", "Family", "Chat", At),
            new("8:live:someone", null, null, null),
        ];

        Assert.Equal(
            "# 3 chats | times in UTC+08:00\n"
            + "19:family@thread.v2 | Family | last 2026-01-02 07:30:00\n"
            + "19:classmates@thread.v2 | Class Reunion | last 2026-01-01 07:30:00\n"
            + "8:live:someone | (no topic) | last -\n",
            McpText.Chats(chats, Taipei, limit: 30));
    }

    // Most of an account's chats haven't moved in years: only the limit most recently active ones are kept, the header gives the total, and the last line the offset of the next page
    [Fact]
    public void Chats_keep_only_the_most_recent_up_to_limit()
    {
        ConversationDto[] chats =
        [
            new("19:old@thread.skype", null, "Chat", At.AddYears(-8)),
            new("19:family@thread.v2", "Family", "Chat", At),
            new("19:empty@thread.v2", null, null, null),
            new("19:classmates@thread.v2", "Class Reunion", "Chat", At.AddDays(-1)),
        ];

        Assert.Equal(
            "# 2 of 4 chats | times in UTC+08:00\n"
            + "19:family@thread.v2 | Family | last 2026-01-02 07:30:00\n"
            + "19:classmates@thread.v2 | Class Reunion | last 2026-01-01 07:30:00\n"
            + "# more: offset=2 (2 chats not shown)\n",
            McpText.Chats(chats, Taipei, limit: 2));
    }

    // The previous page's offset goes on to older chats, including those without a topic
    [Fact]
    public void Chats_offset_pages_include_older_chats_without_topics()
    {
        ConversationDto[] chats =
        [
            new("19:family@thread.v2", "Family", "Chat", At),
            new("19:classmates@thread.v2", "Class Reunion", "Chat", At.AddDays(-1)),
            new("19:old@thread.skype", "Old chat", "Chat", At.AddYears(-8)),
            new("8:live:someone", null, null, null),
        ];

        Assert.Equal(
            "# 2 of 4 chats | times in UTC+08:00\n"
            + "19:old@thread.skype | Old chat | last 2018-01-02 07:30:00\n"
            + "8:live:someone | (no topic) | last -\n",
            McpText.Chats(chats, Taipei, limit: 2, offset: 2));
    }

    // Time zones: several ways of writing an offset are accepted; an unknown one gives an McpException (only then does the message reach the agent)
    [Theory]
    [InlineData("+08:00", 8 * 60)]
    [InlineData("+0800", 8 * 60)]
    [InlineData("UTC+8", 8 * 60)]
    [InlineData("-05:30", -(5 * 60 + 30))]
    [InlineData("UTC", 0)]
    [InlineData("", 0)]
    public void ParseZone_accepts_offsets(string spec, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), McpText.ParseZone(spec).GetUtcOffset(At));
    }

    [Fact]
    public void ParseZone_rejects_unknown_names() =>
        Assert.Throws<McpException>(() => McpText.ParseZone("Nowhere/Nothing"));

    // Time parameters: one with an offset uses it, one without is taken in the given time zone
    [Theory]
    [InlineData("2026-01-02T07:30:00+08:00")]
    [InlineData("2026-01-01T23:30:00Z")]
    [InlineData("2026-01-02 07:30")]
    public void ParseTime_reads_iso_or_local_time(string value)
    {
        Assert.Equal(At, McpText.ParseTime(value, Taipei, "since"));
    }

    [Fact]
    public void ParseTime_rejects_garbage_and_allows_empty()
    {
        Assert.Null(McpText.ParseTime(null, Taipei, "since"));
        var ex = Assert.Throws<McpException>(() => McpText.ParseTime("yesterday", Taipei, "since"));
        Assert.Contains("since", ex.Message);
    }
}
