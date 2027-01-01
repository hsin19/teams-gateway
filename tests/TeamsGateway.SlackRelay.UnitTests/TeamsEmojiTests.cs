using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Formatting;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>Teams emoji code → the character to show / Slack's emoji name. The codes have all appeared in real data.</summary>
public class TeamsEmojiTests
{
    [Theory]
    [InlineData("heart", "❤️", "heart")]
    [InlineData("like", "👍", "+1")]
    [InlineData("LIKE", "👍", "+1")]
    [InlineData("1f440_eyes", "👀", "eyes")]                         // the Unicode kind: Teams' name happens to be Slack's
    [InlineData("1f4cc_pushpin", "📌", "pushpin")]
    [InlineData("2705_whiteheavycheckmark", "✅", "white_check_mark")] // names that differ come from a table
    [InlineData("1f197_squaredok", "🆗", "ok")]
    [InlineData("fistbump-tone1", "👊🏻", "punch::skin-tone-2")]      // skin tone: Teams tone1 = Slack skin-tone-2
    [InlineData("yes-tone2", "👍🏼", "+1::skin-tone-3")]
    [InlineData("praying-tone1", "🙏🏻", "pray::skin-tone-2")]
    public void Known_codes(string key, string glyph, string slack)
    {
        Assert.Equal(glyph, TeamsEmoji.Glyph(key));
        Assert.Equal(slack, TeamsEmoji.SlackName(key));
    }

    // No match: show the raw code and add no native reaction
    [Theory]
    [InlineData("likeWithFaceMSER")]
    [InlineData("somethingnew-tone3")]
    public void Unknown_codes_show_the_key_and_have_no_slack_name(string key)
    {
        Assert.Equal($"({key})", TeamsEmoji.Glyph(key));
        Assert.Null(TeamsEmoji.SlackName(key));
    }
}
