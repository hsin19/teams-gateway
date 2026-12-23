using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TeamsGateway.Gateway.Events;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>webhook 用的 HttpClient 實際組出來的樣子：目標網址是訂閱者自己填的，擋內網（<see cref="WebhookTargetGuard"/>）只在直接連線時有效。</summary>
public class WebhookHttpClientTests
{
    [Fact]
    public void Webhooks_connect_directly_to_the_target()
    {
        using var services = Services();

        var primary = Assert.IsType<SocketsHttpHandler>(Handlers(services)[^1]);

        Assert.False(primary.AllowAutoRedirect); // 公開的網址可以 redirect 到內網
        Assert.False(primary.UseProxy);          // 走 proxy 的話檢查到的是 proxy 的 IP
        Assert.NotNull(primary.ConnectCallback);
    }

    // 預設的 circuit breaker 是整個 client 共用：一個掛掉的目標會連累其他目標。重送由 WebhookSink 管
    [Fact]
    public void Webhooks_do_not_share_the_default_resilience()
    {
        using var services = Services();

        Assert.DoesNotContain(Handlers(services), h => h.GetType().Name.Contains("Resilience", StringComparison.Ordinal));
        Assert.Contains(Handlers(services, "other"), h => h.GetType().Name.Contains("Resilience", StringComparison.Ordinal)); // 認得出來才算數
    }

    [Theory]
    [InlineData(null, true)] // 沒設 = 開
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Webhook_sink_can_be_turned_off(string? enabled, bool expected)
    {
        using var services = Services(enabled);

        Assert.Equal(expected, services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IEventSink)));
    }

    private static ServiceProvider Services(string? sinkEnabled = null)
    {
        var builder = Host.CreateApplicationBuilder();
        if (sinkEnabled is not null)
            builder.Configuration["Gateway:Sinks:Webhook:Enabled"] = sinkEnabled;
        builder.AddServiceDefaults();
        builder.AddGatewayEvents();
        return builder.Services.BuildServiceProvider();
    }

    private static List<HttpMessageHandler> Handlers(ServiceProvider services, string client = WebhookSink.HttpClientName)
    {
        var handlers = new List<HttpMessageHandler>();
        for (var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(client); handler is not null; handler = (handler as DelegatingHandler)?.InnerHandler)
            handlers.Add(handler);
        return handlers;
    }
}
