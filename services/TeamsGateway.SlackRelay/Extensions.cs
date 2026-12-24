using Microsoft.Extensions.Options;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay;

public static class Extensions
{
    public static void AddRelayServices(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<RelayOptions>().BindConfiguration("Relay");

        // SSE 是長連線，刻意不走 IHttpClientFactory——ServiceDefaults 對 factory client 預設套的
        // resilience handler 有 ~30s timeout 會掐斷串流。單一 app-lifetime 的 HttpClient 正合適。
        builder.Services.AddSingleton(sp =>
        {
            var gateway = sp.GetRequiredService<IOptions<RelayOptions>>().Value.Gateway;
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) })
            {
                BaseAddress = new Uri(gateway.BaseUrl),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            if (!string.IsNullOrWhiteSpace(gateway.ApiKey))
                http.DefaultRequestHeaders.Authorization = new("Bearer", gateway.ApiKey);
            return new GatewayEventStream(http, sp.GetRequiredService<ILogger<GatewayEventStream>>());
        });

        // 收事件的來源（ADR 0006）：換傳輸 = 多一個 IEventSource 實作 + Relay:Source，RelayWorker 不用改
        var source = builder.Configuration["Relay:Source"] ?? "Sse";
        if (!string.Equals(source, "Sse", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported Relay:Source '{source}' (only Sse is supported)");
        builder.Services.AddSingleton<IEventSource, SseEventSource>();

        // 只進 /health；/alive 照 ServiceDefaults 只看 process 有沒有回應
        builder.Services.AddHealthChecks().AddCheck<RelayHealthCheck>("relay");

        // Slack 是短請求，走 factory：resilience 的 transient retry 反而有用
        builder.Services.AddHttpClient<SlackClient>((sp, http) =>
        {
            var slack = sp.GetRequiredService<IOptions<RelayOptions>>().Value.Slack;
            http.BaseAddress = new Uri("https://slack.com/api/");
            if (!string.IsNullOrWhiteSpace(slack.BotToken))
                http.DefaultRequestHeaders.Authorization = new("Bearer", slack.BotToken);
        });

        // 查 gateway /v1/status、/v1/chats、代抓圖片 /v1/media、發話的短請求，走 factory（發話是 POST，resilience 不會重送）
        builder.Services.AddHttpClient<GatewayStatusClient>(ConfigureGateway);
        builder.Services.AddHttpClient<GatewayMediaClient>(ConfigureGateway);
        builder.Services.AddHttpClient<GatewaySendClient>(ConfigureGateway);

        builder.Services.AddSingleton<MessageLinks>();
        builder.Services.AddSingleton<SlackBotIdentity>();
        builder.Services.AddSingleton<TeamsAccount>();
        builder.Services.AddSingleton<SendTracker>();
        builder.Services.AddHostedService<RelayWorker>();

        // Slack → Teams 發話（ADR 0012）：沒設 Relay:Slack:AppToken 時 Socket Mode 不連，其他照常
        builder.Services.AddSingleton<ISlackEnvelopeHandler, SlackSender>();
        builder.Services.AddSingleton<SlackSocketMode>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SlackSocketMode>());
        builder.Services.AddSingleton<ISlackSocket>(sp => sp.GetRequiredService<SlackSocketMode>());
        builder.Services.AddHostedService<AuthMonitor>();
        builder.Services.AddHostedService<RouteLogger>();
    }

    private static void ConfigureGateway(IServiceProvider sp, HttpClient http)
    {
        var gateway = sp.GetRequiredService<IOptions<RelayOptions>>().Value.Gateway;
        http.BaseAddress = new Uri(gateway.BaseUrl);
        if (!string.IsNullOrWhiteSpace(gateway.ApiKey))
            http.DefaultRequestHeaders.Authorization = new("Bearer", gateway.ApiKey);
    }
}
