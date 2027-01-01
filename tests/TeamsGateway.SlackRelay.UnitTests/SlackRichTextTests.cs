using System.Text.Json;
using TeamsGateway.SlackRelay.Formatting;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>Slack message → the HTML sent to Teams (ADR 0012).</summary>
public class SlackRichTextTests
{
    private const string Bot = "UBOT";

    private static string? UserName(string id) => id == "U2" ? "Alice" : null;

    private static string? ChannelName(string id) => id == "C9" ? "general" : null;

    // Every rich_text structure becomes the matching HTML; the leading @bot and the whitespace after it are removed, and a @person within a sentence becomes the name
    [Fact]
    public void Rich_text_becomes_html_without_the_leading_mention()
    {
        var blocks = Blocks("""
            [{"type":"rich_text","elements":[
              {"type":"rich_text_section","elements":[
                {"type":"user","user_id":"UBOT"},{"type":"text","text":" hi "},
                {"type":"text","text":"bold","style":{"bold":true}},{"type":"text","text":" "},
                {"type":"text","text":"it","style":{"italic":true}},{"type":"text","text":" "},
                {"type":"text","text":"gone","style":{"strike":true}},{"type":"text","text":" "},
                {"type":"text","text":"x<y","style":{"code":true}},{"type":"text","text":" "},
                {"type":"link","url":"https://example.com?a=1&b=2","text":"site"},{"type":"text","text":" "},
                {"type":"emoji","name":"thumbsup","unicode":"1f44d-1f3fb"},{"type":"text","text":" "},
                {"type":"emoji","name":"teams-relay"},{"type":"text","text":" ask "},
                {"type":"user","user_id":"U2"},{"type":"text","text":" in "},
                {"type":"channel","channel_id":"C9"},{"type":"text","text":"\nline 2"}]},
              {"type":"rich_text_list","style":"ordered","elements":[
                {"type":"rich_text_section","elements":[{"type":"text","text":"one"}]},
                {"type":"rich_text_section","elements":[{"type":"text","text":"two"}]}]},
              {"type":"rich_text_quote","elements":[{"type":"text","text":"quoted"}]},
              {"type":"rich_text_preformatted","elements":[{"type":"text","text":"a\nb"}]}]}]
            """);

        var html = SlackRichText.ToHtml("<@UBOT> …", blocks, Bot, UserName, ChannelName);

        Assert.Equal(
            "<p>hi <b>bold</b> <i>it</i> <s>gone</s> <code>x&lt;y</code> <a href=\"https://example.com?a=1&amp;b=2\">site</a> 👍🏻 :teams-relay: "
            + "ask @Alice in #general<br>line 2</p><ol><li>one</li><li>two</li></ol><blockquote>quoted</blockquote><pre>a\nb</pre>",
            html);
    }

    // Without blocks (very rare): fall back to the mrkdwn text. The @, # and links in <…> are all converted, and Slack's entities are decoded and then escaped again
    [Fact]
    public void Mrkdwn_text_is_the_fallback_without_blocks()
    {
        Assert.Equal("<p>hi <a href=\"https://x.com\">site</a> &amp; @Alice #general @here<br>bye</p>",
            SlackRichText.ToHtml("<@UBOT> hi <https://x.com|site> &amp; <@U2> <#C9|general> <!here>\nbye", null, Bot, UserName, ChannelName));
    }

    // Only @bot with nothing after it: the result is empty and isn't sent
    [Fact]
    public void Only_the_mention_is_blank()
    {
        var blocks = Blocks("""[{"type":"rich_text","elements":[{"type":"rich_text_section","elements":[{"type":"user","user_id":"UBOT"},{"type":"text","text":" "}]}]}]""");

        Assert.True(SlackRichText.IsBlank(SlackRichText.ToHtml("<@UBOT> …", blocks, Bot, UserName, ChannelName)));
        Assert.False(SlackRichText.IsBlank("<p>hi</p>"));
    }

    // Only a leading @bot means "send this"; within a sentence it is talk about the bot itself
    [Theory]
    [InlineData("<@UBOT> hi", true)]
    [InlineData("  <@UBOT|teams-relay> hi", true)]
    [InlineData("hey <@UBOT> look", false)]
    [InlineData("<@UBOT2> hi", false)]
    [InlineData(null, false)]
    public void Only_a_leading_mention_counts(string? text, bool expected) =>
        Assert.Equal(expected, SlackRichText.StartsWithMention(text, Bot));

    // The preview in the confirmation: the original text without @bot, each line in a Slack quote
    [Fact]
    public void Preview_quotes_the_text_without_the_mention() =>
        Assert.Equal("> hi *there*\n> second", SlackRichText.Preview("<@UBOT> hi *there*\nsecond", Bot));

    // Cut when too long: a confirmation's section is limited to 3000 characters, and beyond that the whole message can't be posted
    [Fact]
    public void Long_preview_is_truncated()
    {
        var preview = SlackRichText.Preview("<@UBOT> " + new string('x', 5000), Bot);

        Assert.Equal(SlackRichText.PreviewMaxChars + 1, preview.Length);
        Assert.EndsWith("…", preview);
    }

    private static JsonElement Blocks(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
