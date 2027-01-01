using System.Runtime.CompilerServices;

namespace TeamsGateway.Gateway.E2E;

/// <summary>
/// A test that calls a real gateway and really sends messages in Teams: skipped when <c>GATEWAY_API_KEY</c> is not set (no live target),
/// so an ordinary <c>dotnet test</c> never reaches Teams by accident. Add <see cref="MinGatewayVersionAttribute"/> when it needs a minimum version.
/// </summary>
/// <remarks>xunit v3's <c>SkipUnless</c> reads <see cref="GatewayTarget.Configured"/> when the test runs, not at discovery.</remarks>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = "GATEWAY_API_KEY is not set; skipping live E2E canary";
        SkipUnless = nameof(GatewayTarget.Configured);
        SkipType = typeof(GatewayTarget);
    }
}
