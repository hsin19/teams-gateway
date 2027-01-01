using System.Text.Json;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

public class SlackImageBlocksTests
{
    [Fact]
    public void Text_section_then_one_image_block_per_file()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(SlackClient.ImageBlocks("*Alice*: look", ["F1", "F2"]), SlackJsonContext.Default.IReadOnlyListSlackBlock));
        var blocks = json.RootElement.EnumerateArray().ToList();

        Assert.Equal(3, blocks.Count);
        Assert.Equal("section", blocks[0].GetProperty("type").GetString());
        Assert.Equal("mrkdwn", blocks[0].GetProperty("text").GetProperty("type").GetString());
        Assert.Equal("*Alice*: look", blocks[0].GetProperty("text").GetProperty("text").GetString());
        Assert.All(blocks.Skip(1), b => Assert.Equal("image", b.GetProperty("type").GetString()));
        Assert.Equal(["F1", "F2"], blocks.Skip(1).Select(b => b.GetProperty("slack_file").GetProperty("id").GetString()));
    }

    // A section's text is limited to 3000 characters: longer text is split over several blocks, without losing any
    [Fact]
    public void Long_text_splits_into_sections_within_limit()
    {
        var text = new string('a', 7000);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(SlackClient.ImageBlocks(text, ["F1"]), SlackJsonContext.Default.IReadOnlyListSlackBlock));
        var sections = json.RootElement.EnumerateArray()
            .Where(b => b.GetProperty("type").GetString() == "section")
            .Select(b => b.GetProperty("text").GetProperty("text").GetString()!)
            .ToList();

        Assert.Equal(3, sections.Count);
        Assert.All(sections, s => Assert.True(s.Length <= 3000));
        Assert.Equal(text, string.Concat(sections));
    }
}
