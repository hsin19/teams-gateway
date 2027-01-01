using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Formatting;

namespace TeamsGateway.SlackRelay.UnitTests;

public class TeamsTextTests
{
    // Imitates a Teams reply (blockquote) + RichText/Html; the contents are made up
    private const string ReplyHtml =
        "<div>" +
        "<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"1\">" +
        "<p><b><span itemprop=\"mri\" itemid=\"8:live:someone\">Alice&nbsp;</span></b></p>" +
        "<p itemprop=\"preview\">earlier &quot;quoted&quot; text &#128640;</p>" +
        "</blockquote>" +
        "hello &amp; welcome<br>second line</div>";

    [Fact]
    public void Converts_reply_html_to_readable_slack_text()
    {
        var result = TeamsText.ToSlack(ReplyHtml);

        // All tags are removed and all entities decoded (& < > are escaped again for Slack)
        Assert.DoesNotContain("<", result);
        Assert.DoesNotContain("&nbsp;", result);
        Assert.DoesNotContain("&quot;", result);
        Assert.DoesNotContain("&#128640;", result);

        Assert.Contains("🚀", result);                        // &#128640; → emoji
        Assert.Contains("\"quoted\"", result);                 // &quot; → "
        Assert.Contains("hello &amp; welcome", result);        // decoded to & and escaped again, which Slack shows as &
        Assert.Contains("second line", result);                // still there after <br> → line break
        Assert.Contains("> *Alice*", result);                  // quote: the sender in bold
    }

    [Theory]
    [InlineData("just plain text", "just plain text")]
    [InlineData("", "")]
    public void Plain_text_passes_through(string input, string expected) =>
        Assert.Equal(expected, TeamsText.ToSlack(input));

    [Fact]
    public void Null_is_safe() => Assert.Equal("", TeamsText.ToSlack(null));

    // An @mention has to show that someone is being called: bold + @. The names are made up
    private const string Mention = "<span itemtype=\"http://schema.skype.com/Mention\" itemscope=\"\" itemid=\"0\">";

    [Theory]
    [InlineData($"<p>{Mention}Alice 🚀</span>&nbsp;{Mention}Bob Lee</span></p>", "*@Alice 🚀* *@Bob Lee*")]
    [InlineData($"<p>Loop {Mention}Carol Wu</span></p>", "Loop *@Carol Wu*")]
    [InlineData($"<p>Hi {Mention}Someone</span>, see this.</p>", "Hi *@Someone*, see this.")]
    [InlineData($"<p>{Mention}A</span>{Mention}B</span></p>", "*@A* *@B*")]                    // a space goes between two adjacent mentions
    [InlineData($"<p>請{Mention}小明</span>看一下</p>", "請 *@小明* 看一下")]                      // next to Chinese text: bold only works with a space
    [InlineData($"<p>{Mention}A &amp; &lt;B&gt;</span></p>", "*@A &amp; &lt;B&gt;*")]           // names have to be escaped too
    [InlineData($"<p>{Mention}&nbsp;</span>hi</p>", "hi")]                                       // an empty mention is removed
    public void Mentions_are_bold_with_at_sign(string html, string expected) =>
        Assert.Equal(expected, TeamsText.ToSlack(html));

    // Teams' HTML has \r\n between paragraphs (here with one that only has an image in between): the result must have no blank lines
    [Fact]
    public void Crlf_between_paragraphs_leaves_no_blank_lines() =>
        Assert.Equal(
            "first line\nsecond line",
            TeamsText.ToSlack("<p>first line</p>\r\n<p><img src=\"https://us-api.asm.skype.com/v1/objects/0-x/views/imgo\"></p>\r\n<p>second line</p>\n"));

    // Slack syntax typed in Teams must not work in Slack: @channel, disguised links, user mentions
    [Theory]
    [InlineData("<p>&lt;!channel&gt; urgent</p>", "&lt;!channel&gt; urgent")]
    [InlineData("<p>&lt;https://evil.example|https://bank.example&gt;</p>", "&lt;https://evil.example|https://bank.example&gt;")]
    [InlineData("<p>hi &lt;@U012345&gt;</p>", "hi &lt;@U012345&gt;")]
    [InlineData("a & b", "a &amp; b")]
    [InlineData("<p>literally &amp;lt;</p>", "literally &amp;lt;")] // decoded only once: what was typed is a literal &lt;
    public void Slack_control_characters_are_escaped(string input, string expected) =>
        Assert.Equal(expected, TeamsText.ToSlack(input));

    [Fact]
    public void Quote_author_and_text_are_escaped()
    {
        const string html =
            "<blockquote itemscope=\"\" itemid=\"1\"><strong itemprop=\"mri\">&lt;!here&gt;</strong>" +
            "<p itemprop=\"preview\">&lt;!channel&gt; &amp; more</p></blockquote><p>reply</p>";

        var result = TeamsText.ToSlack(html);

        Assert.Contains("> *&lt;!here&gt;*", result);
        Assert.Contains("> &lt;!channel&gt; &amp; more", result);
        Assert.DoesNotContain("<!", result);
    }

    private static string QuoteHtml(string id, string author, string preview) =>
        $"<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"{id}\">" +
        $"<strong itemprop=\"mri\">{author}</strong><span itemprop=\"time\" itemid=\"{id}\"></span><p itemprop=\"preview\">{preview}</p></blockquote>";

    [Fact]
    public void Quotes_reads_id_and_trimmed_author()
    {
        Assert.Equal([new TeamsText.QuotedMessage("1792522584402", "Bob")], TeamsText.Quotes(QuoteHtml("1792522584402", "Bob", "x") + "<p>reply</p>"));
        Assert.Equal("Alice", TeamsText.Quotes(ReplyHtml).Single().Author); // the trailing &nbsp; has to go
        Assert.Equal("8:live:someone", TeamsText.Quotes(ReplyHtml).Single().AuthorMri);
    }

    // The author's name in the HTML can't be trusted: use the name found by MRI, and the HTML's only when there is none
    [Fact]
    public void Quote_author_is_resolved_by_mri_when_known()
    {
        Assert.Contains("> *Alice Chen*", TeamsText.ToSlack(ReplyHtml, nameOf: mri => mri == "8:live:someone" ? "Alice Chen" : null));
        Assert.Contains("> *Alice*", TeamsText.ToSlack(ReplyHtml, nameOf: _ => null));
    }

    [Fact]
    public void Quotes_empty_when_not_a_reply()
    {
        Assert.Empty(TeamsText.Quotes("<p>just a message</p>"));
        Assert.Empty(TeamsText.Quotes(null));
    }

    // One Teams message can quote several at once: every one has to be read, in the order they appear
    [Fact]
    public void Quotes_reads_every_quoted_message_in_order()
    {
        var html = QuoteHtml("100", "Alice", "123") + "<p></p>" + QuoteHtml("200", "Bob", "456") + "<p>789</p>";

        Assert.Equal(["100", "200"], TeamsText.Quotes(html).Select(q => q.Id));
    }

    // Quotes that became links aren't drawn; those without one (never relayed, say) are still drawn as a blockquote and must not vanish altogether
    [Fact]
    public void Only_linked_quotes_are_dropped()
    {
        var html = QuoteHtml("100", "Alice", "123") + "<p></p>" + QuoteHtml("200", "Bob", "456") + "<p>789</p>";

        Assert.Equal("> *Bob*\n> 456\n789", TeamsText.ToSlack(html, new HashSet<string> { "100" }));
    }

    [Fact]
    public void Drops_linked_quote()
    {
        const string html =
            "<blockquote itemscope=\"\" itemid=\"1\"><strong itemprop=\"mri\">Bob</strong>" +
            "<p itemprop=\"preview\">quoted</p></blockquote><p>my reply</p>";
        var result = TeamsText.ToSlack(html, new HashSet<string> { "1" });

        Assert.DoesNotContain(">", result);     // no quote at all
        Assert.DoesNotContain("quoted", result);
        Assert.Equal("my reply", result);
    }

    // The reply above, the quote below: there should be no big gap of blank lines
    [Fact]
    public void Reply_then_quote_has_no_blank_line_gaps()
    {
        const string html =
            "<p>Hi <span itemtype=\"http://schema.skype.com/Mention\">Someone</span>,</p>" +
            "<p>a reply line.</p>" +
            "<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"1\">" +
            "<strong itemprop=\"mri\">Bob</strong><span itemprop=\"time\"></span>" +
            "<p itemprop=\"preview\">quoted text</p></blockquote>";

        var result = TeamsText.ToSlack(html);

        Assert.DoesNotContain("\n\n", result);     // reduced to single line breaks, no blank lines
        Assert.Contains("a reply line.", result);
        Assert.Contains("> *Bob*", result);        // quote: the sender in bold
        Assert.Contains("> quoted text", result);
    }

    // The quote above, the reply below: the result has to start with "> " (only then does Format put it on its own line, where it renders as a blockquote)
    [Fact]
    public void Quote_then_reply_starts_with_quote()
    {
        const string html =
            "<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"1\">" +
            "<strong itemprop=\"mri\">Carol</strong><span itemprop=\"time\"></span>" +
            "<p itemprop=\"preview\">earlier msg</p></blockquote>" +
            "<p>my response.</p>";

        var result = TeamsText.ToSlack(html);

        Assert.StartsWith("> *Carol*", result);
        Assert.Contains("> earlier msg", result);
        Assert.Contains("my response.", result);
        Assert.DoesNotContain("\n\n", result);
    }

    // Inline images: only this message's own Teams media images count, not those in a quote or from the emoji CDN; the image itself leaves no text
    [Fact]
    public void ImageUrls_returns_own_teams_media_only()
    {
        const string html =
            "<blockquote itemscope=\"\" itemid=\"1\"><strong itemprop=\"mri\">Bob</strong>" +
            "<p itemprop=\"preview\"><img src=\"https://us-api.asm.skype.com/v1/objects/0-quoted/views/imgo\"></p></blockquote>" +
            "<p>look<img itemtype=\"http://schema.skype.com/AMSImage\" alt=\"image\" " +
            "src=\"https://us-api.asm.skype.com/v1/objects/0-ea-d4-abc/views/imgo\" width=\"250\"></p>" +
            "<p><img itemtype=\"http://schema.skype.com/Emoji\" src=\"https://statics.teams.cdn.live.net/evergreen-assets/emoji/smile.png\"></p>" +
            "<p><img itemtype=\"http://schema.skype.com/AMSImage\" src=\"https://us-api.asm.skype.com/v1/objects/0-ea-d4-abc/views/imgo\"></p>";

        var urls = TeamsText.ImageUrls(html);

        Assert.Equal(["https://us-api.asm.skype.com/v1/objects/0-ea-d4-abc/views/imgo"], urls); // a repeated one counts once
        Assert.Equal("look", TeamsText.ToSlack(html, new HashSet<string> { "1" }));
    }

    // Attachments: only an image type the gateway can fetch (it has a preview image, or is only in OneDrive with a 1drv.ms share link) counts as an image; a video with a thumbnail is an ordinary file too
    // (Teams sometimes gives an empty string: the image is only in OneDrive and the media service has no preview, which counts as none)
    [Theory]
    [InlineData("jpg", "https://us-api.asm.skype.com/v1/objects/0-a/views/imgo", null, true)]
    [InlineData("PNG", "https://us-api.asm.skype.com/v1/objects/0-b/views/imgo", null, true)]
    [InlineData("mp4", "https://us-api.asm.skype.com/v1/objects/0-c/views/imgo", null, false)]
    [InlineData("png", "", "https://1drv.ms/i/c/x/abc", true)]
    [InlineData("jpg", null, "https://1drv.ms/i/c/x/abc", true)]
    [InlineData("jpg", null, null, false)]
    [InlineData("png", "", "https://example.com/x.png", false)]
    [InlineData("pdf", null, "https://1drv.ms/b/c/x/def", false)]
    public void IsImage_needs_image_type_and_a_url_the_gateway_can_fetch(string type, string? previewUrl, string? shareUrl, bool expected) =>
        Assert.Equal(expected, TeamsText.IsImage(new AttachmentDto("f", type, previewUrl, shareUrl)));

    // Which URL to fetch: the preview image when there is one (the relay then replaces it with the original), the share link when it is only in OneDrive
    [Fact]
    public void ImageUrl_prefers_the_preview_over_the_share_link()
    {
        const string preview = "https://us-api.asm.skype.com/v1/objects/0-a/views/imgo";
        const string share = "https://1drv.ms/i/c/x/abc";

        Assert.Equal(preview, TeamsText.ImageUrl(new AttachmentDto("a.png", "png", preview, share)));
        Assert.Equal(share, TeamsText.ImageUrl(new AttachmentDto("a.png", "png", null, share)));
        Assert.Null(TeamsText.ImageUrl(new AttachmentDto("a.png", "png", null, null)));
    }

    // A views/imgo preview is replaced by the original of the same object; other URLs are left alone
    [Theory]
    [InlineData("https://us-api.asm.skype.com/v1/objects/0-a/views/imgo", "https://us-api.asm.skype.com/v1/objects/0-a/views/imgpsh_fullsize_anim")]
    [InlineData("https://experimental-api.asm.skype.com/v1/objects/0-b/views/imgo", "https://experimental-api.asm.skype.com/v1/objects/0-b/views/imgpsh_fullsize_anim")]
    [InlineData("https://us-api.asm.skype.com/v1/objects/0-c/views/imgpsh_fullsize_anim", null)]
    [InlineData("https://us-api.asm.skype.com/v1/objects/0-d/views/imgt1", null)]
    public void FullSizeImageUrl_swaps_the_preview_view_for_the_original(string url, string? expected) =>
        Assert.Equal(expected, TeamsText.FullSizeImageUrl(url));

    [Fact]
    public void ImageUrls_empty_without_images()
    {
        Assert.Empty(TeamsText.ImageUrls("<p>no pictures</p>"));
        Assert.Empty(TeamsText.ImageUrls(null));
    }
}
