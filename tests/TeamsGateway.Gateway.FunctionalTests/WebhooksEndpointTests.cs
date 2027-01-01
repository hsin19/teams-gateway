using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>Webhook registration: the target URL can't use the gateway to reach the internal network or metadata, and only events after the registration are delivered.</summary>
public sealed class WebhooksEndpointTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://127.0.0.1:8080/admin/api-keys")]
    [InlineData("http://[::1]/hook")]
    [InlineData("http://10.0.0.5/hook")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/hook")]
    [InlineData("not a url")]
    public async Task Rejects_unsafe_targets(string targetUrl)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.PostAsJsonAsync("/v1/webhooks", new { targetUrl }, ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Accepts_public_https_target_and_stores_secret_encrypted()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);
        var secret = "s3cret-" + Guid.NewGuid().ToString("N");

        var resp = await client.PostAsJsonAsync("/v1/webhooks", new { targetUrl = "https://hooks.example.com/teams", secret }, ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var id = (await resp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        await using var scope = fx.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>().CreateDbContextAsync(ct);
        var stored = (await db.WebhookSubscriptions.SingleAsync(w => w.Id == id, ct)).Secret;
        Assert.DoesNotContain(secret, stored); // not in plain text in the DB
        Assert.Equal(secret, scope.ServiceProvider.GetRequiredService<WebhookSecretProtector>().Unprotect(stored));
    }

    // Events from before the registration aren't sent: the cursor starts at the newest sequence number at that moment
    [Fact]
    public async Task New_webhook_starts_after_the_latest_event()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = fx.Services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            db.PublishedEvents.Add(new PublishedEvent { MessageId = "1", ConversationId = "19:x@thread.v2", Payload = "{}", PublishedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        var latest = await EventLog.MaxSeqAsync(factory, ct);
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.PostAsJsonAsync("/v1/webhooks", new { targetUrl = "https://hooks.example.com/later" }, ct);

        var id = (await resp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        await using var check = await factory.CreateDbContextAsync(ct);
        Assert.Equal(latest, (await check.WebhookSubscriptions.SingleAsync(w => w.Id == id, ct)).DeliveredSeq);
    }
}
