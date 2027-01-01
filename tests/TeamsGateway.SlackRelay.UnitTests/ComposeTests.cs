using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>Sender and text: the text always starts on its own line, whether it has one line or several, so messages look alike.</summary>
public class ComposeTests
{
    [Theory]
    [InlineData("hi", "*Alice*:\nhi")]
    [InlineData("line 1\nline 2", "*Alice*:\nline 1\nline 2")]
    [InlineData("> *Bob*\n> quoted\nreply", "*Alice*:\n> *Bob*\n> quoted\nreply")]
    [InlineData("", "*Alice*:")] // only images / attachments
    public void Body_always_starts_on_its_own_line(string body, string expected) =>
        Assert.Equal(expected, RelayWorker.Compose("*Alice*:", body));
}
