using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;

namespace TeamsGateway.SlackRelay.UnitTests;

public class VersionLabelTests
{
    // The original's version = its message id (send time); after an edit, version = the edit time
    [Fact]
    public void Original_version_is_labelled_with_send_time()
    {
        var label = RelayWorker.VersionLabel("1792640000000", 1792640000000);

        Assert.StartsWith("_Original_", label);
        Assert.Contains("<!date^1792640000^", label); // Slack's date format takes Unix seconds
    }

    [Fact]
    public void Edited_version_is_labelled_with_edit_time()
    {
        var label = RelayWorker.VersionLabel("1792640000000", 1792640480711);

        Assert.StartsWith("_Edited_", label);
        Assert.Contains("<!date^1792640480^", label);
        Assert.Contains("|2026-", label); // a client that doesn't support the date format shows the fallback
    }
}
