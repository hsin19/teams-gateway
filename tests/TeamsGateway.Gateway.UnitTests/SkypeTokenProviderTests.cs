using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class SkypeTokenProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly SkypeToken Fresh = new("new-token", "live:me", Now.AddHours(20));

    // Several requests get a 401 at once: once the first has refreshed the token, those queued behind it find a new one and use it
    [Fact]
    public void Reuses_token_someone_else_just_minted() =>
        Assert.True(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: "old-token", Now));

    [Fact]
    public void Remints_when_cached_token_is_the_rejected_one() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: "new-token", Now));

    [Fact]
    public void Remints_when_cached_token_is_about_to_expire() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh with { ExpiresAt = Now.AddMinutes(5) }, rejectedToken: "old-token", Now));

    // A refresh forced by an admin (without naming a refused token) always gets a new one
    [Fact]
    public void Forced_refresh_always_remints() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: null, Now));

    [Fact]
    public void Remints_without_cache() =>
        Assert.False(SkypeTokenProvider.CanReuse(null, rejectedToken: "old-token", Now));

    // Our own messages come back with from as 8:<skypeid>
    [Fact]
    public void Mri_is_the_skype_id_with_the_user_prefix() =>
        Assert.Equal("8:live:me", Fresh.Mri);

    // A caller that cancels (disconnected, shutting down) is not a failed authentication: recorded as one, the relay would wrongly report "Teams sync interrupted"
    [Fact]
    public async Task Cancelled_request_is_not_an_auth_failure()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var provider = new SkypeTokenProvider(new SecureStore(new CancellingDb(caller), new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAsync(caller.Token));

        Assert.Null(provider.LastFailureAt);
    }

    /// <summary>The caller cancels halfway through a token refresh (while the cookies are read).</summary>
    private sealed class CancellingDb(CancellationTokenSource caller) : IDbContextFactory<GatewayDbContext>
    {
        public GatewayDbContext CreateDbContext()
        {
            caller.Cancel();
            throw new OperationCanceledException(caller.Token);
        }
    }
}
