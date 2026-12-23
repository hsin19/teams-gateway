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

    // 好幾個請求同時 401：第一個重換完，後面排隊的拿到的已經是新 token，直接用
    [Fact]
    public void Reuses_token_someone_else_just_minted() =>
        Assert.True(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: "old-token", Now));

    [Fact]
    public void Remints_when_cached_token_is_the_rejected_one() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: "new-token", Now));

    [Fact]
    public void Remints_when_cached_token_is_about_to_expire() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh with { ExpiresAt = Now.AddMinutes(5) }, rejectedToken: "old-token", Now));

    // admin 強制換（沒指定被拒的）一律重換
    [Fact]
    public void Forced_refresh_always_remints() =>
        Assert.False(SkypeTokenProvider.CanReuse(Fresh, rejectedToken: null, Now));

    [Fact]
    public void Remints_without_cache() =>
        Assert.False(SkypeTokenProvider.CanReuse(null, rejectedToken: "old-token", Now));

    // 自己發的訊息推回來時 from 是 8:<skypeid>
    [Fact]
    public void Mri_is_the_skype_id_with_the_user_prefix() =>
        Assert.Equal("8:live:me", Fresh.Mri);

    // 呼叫端自己取消（斷線、關機）不是認證失敗：記成失敗的話 relay 會誤發「Teams 同步中斷」
    [Fact]
    public async Task Cancelled_request_is_not_an_auth_failure()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var provider = new SkypeTokenProvider(new SecureStore(new CancellingDb(caller), new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAsync(caller.Token));

        Assert.Null(provider.LastFailureAt);
    }

    /// <summary>換 token 換到一半（讀 cookie 時）呼叫端取消。</summary>
    private sealed class CancellingDb(CancellationTokenSource caller) : IDbContextFactory<GatewayDbContext>
    {
        public GatewayDbContext CreateDbContext()
        {
            caller.Cancel();
            throw new OperationCanceledException(caller.Token);
        }
    }
}
