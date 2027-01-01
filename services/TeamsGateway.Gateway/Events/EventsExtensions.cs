using Microsoft.Extensions.Options;

namespace TeamsGateway.Gateway.Events;

public static class EventsExtensions
{
    /// <summary>
    /// The event outlets (ADR 0006): the "there is a new event" notification, each sink, and cleaning the internal
    /// event log.
    /// </summary>
    public static void AddGatewayEvents(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<GatewayEventBus>();

        // Event outlets: Gateway:Sinks:<name>:Enabled turns one off (not set = on).
        var gatewayOptions = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new GatewayOptions();
        if (gatewayOptions.IsSinkEnabled(WebhookSink.SinkName))
        {
            builder.Services.AddSingleton<WebhookSink>();
            builder.Services.AddSingleton<IEventSink>(sp => sp.GetRequiredService<WebhookSink>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookSink>());
        }
        builder.Services.AddSingleton<WebhookSecretProtector>();
        var webhookHttp = builder.Services.AddHttpClient(WebhookSink.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30));
#pragma warning disable EXTEXP0001 // an experimental API, but the only one that removes a handler ConfigureHttpClientDefaults added
        webhookHttp.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        webhookHttp.ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var allowPrivate = sp.GetRequiredService<IOptions<GatewayOptions>>().Value.WebhookAllowPrivateNetworks;
                return new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectCallback = (context, ct) => WebhookTargetGuard.ConnectAsync(context, allowPrivate, ct),
                };
            });
        builder.Services.AddHostedService<PublishedEventPruner>();
    }
}
