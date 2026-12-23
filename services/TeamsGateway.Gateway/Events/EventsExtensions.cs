using Microsoft.Extensions.Options;

namespace TeamsGateway.Gateway.Events;

public static class EventsExtensions
{
    /// <summary>事件出口（ADR 0006）：「有新事件」的通知、各 sink、內部事件 log 的清理。</summary>
    public static void AddGatewayEvents(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<GatewayEventBus>();

        // 事件出口：Gateway:Sinks:<名稱>:Enabled 可關（沒設 = 開）
        var gatewayOptions = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new GatewayOptions();
        if (gatewayOptions.IsSinkEnabled(WebhookSink.SinkName))
        {
            builder.Services.AddSingleton<WebhookSink>();
            builder.Services.AddSingleton<IEventSink>(sp => sp.GetRequiredService<WebhookSink>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookSink>());
        }
        builder.Services.AddSingleton<WebhookSecretProtector>();
        var webhookHttp = builder.Services.AddHttpClient(WebhookSink.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30));
#pragma warning disable EXTEXP0001 // 實驗性 API；要拿掉 ConfigureHttpClientDefaults 加的 handler 只有它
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
