namespace TeamsGateway.Gateway.E2E;

/// <summary>How the version minimum reads the target's <c>/version</c>: doesn't call a gateway, so an ordinary <c>dotnet test</c> runs it too.</summary>
public class GatewayVersionTests
{
    // A released version is compared by its numbers; a local build (0.0.0-dev) and anything unreadable give null, and the minimum doesn't apply
    [Theory]
    [InlineData("0.7.0+cce51a8", "0.7.0")]
    [InlineData("1.2.3-rc.1+abc1234", "1.2.3")]
    [InlineData("0.0.0-dev+abc1234", null)]
    [InlineData("unknown", null)]
    public void Version_text_is_parsed_for_the_gate(string text, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), GatewayTarget.ParseVersion(text));
}
