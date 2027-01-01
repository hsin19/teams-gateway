using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TeamsGateway.Gateway.Events;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>The HttpClient for webhooks as it is really put together: subscribers fill in the target URL themselves, and the block on internal networks (<see cref="WebhookTargetGuard"/>) only works on direct connections.</summary>
public class WebhookHttpClientTests
{
    [Fact]
    public void Webhooks_connect_directly_to_the_target()
    {
        using var services = Services();

        var primary = Assert.IsType<SocketsHttpHandler>(Handlers(services)[^1]);

        Assert.False(primary.AllowAutoRedirect); // a public URL can redirect to the internal network
        Assert.False(primary.UseProxy);          // with a proxy, the IP checked would be the proxy's
        Assert.NotNull(primary.ConnectCallback);
    }

    // The default circuit breaker is shared by the whole client: one dead target would drag the others down. WebhookSink handles resending
    [Fact]
    public void Webhooks_do_not_share_the_default_resilience()
    {
        using var services = Services();

        Assert.DoesNotContain(Handlers(services), h => h.GetType().Name.Contains("Resilience", StringComparison.Ordinal));
        Assert.Contains(Handlers(services, "other"), h => h.GetType().Name.Contains("Resilience", StringComparison.Ordinal)); // only counts if it can be recognized
    }

    [Theory]
    [InlineData(null, true)] // not set = on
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
