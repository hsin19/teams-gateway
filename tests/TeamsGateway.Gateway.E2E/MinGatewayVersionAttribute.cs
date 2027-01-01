using System.Reflection;
using Xunit.v3;

namespace TeamsGateway.Gateway.E2E;

/// <summary>
/// Skips when the target gateway is older than <see cref="Minimum"/>: when a feature is merged but not deployed yet, the daily canary doesn't turn red because the old version lacks it.
/// A local build (<c>0.0.0-dev</c>) always runs; so does a version that can't be read (no connection, unreadable), so that the real error shows.
/// Without a live target (no API key) nothing is checked; the test itself is skipped.
/// </summary>
/// <remarks>
/// In xunit v3, <c>Assert.Skip</c> in <see cref="BeforeAfterTestAttribute.Before"/> counts as skipped, and the test body doesn't run.
/// <c>[Fact(Skip = …)]</c> is fixed at discovery, and <c>SkipUnless</c> can only name a static property without parameters, so neither can carry a version.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class MinGatewayVersionAttribute(string minimum) : BeforeAfterTestAttribute
{
    public string Minimum { get; } = minimum;

    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (!GatewayTarget.Configured)
            return;
        // Before only has a synchronous form; the version is read once per test run
        var target = GatewayTarget.Version.Value.GetAwaiter().GetResult();
        Assert.SkipWhen(target is { } v && v < Version.Parse(Minimum), $"Gateway {target} is older than {Minimum}; skipping");
    }
}
