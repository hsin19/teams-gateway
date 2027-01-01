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

        // SSE is a long connection and deliberately does not go through IHttpClientFactory: the resilience handler
        // ServiceDefaults adds to factory clients has a timeout of ~30s, which would cut the stream. One HttpClient for
        // the app's lifetime is just right.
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

        // Where events come from (ADR 0006): another transport = one more IEventSource implementation + Relay:Source,
        // without changing RelayWorker.
        var source = builder.Configuration["Relay:Source"] ?? "Sse";
        if (!string.Equals(source, "Sse", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported Relay:Source '{source}' (only Sse is supported)");
        builder.Services.AddSingleton<IEventSource, SseEventSource>();

        // Only in /health; /alive, as ServiceDefaults has it, only looks at whether the process responds.
        builder.Services.AddHealthChecks().AddCheck<RelayHealthCheck>("relay");

        // Slack calls are short requests, so they use the factory: there, resilience's retries of passing errors do
        // help.
        builder.Services.AddHttpClient<SlackClient>((sp, http) =>
        {
            var slack = sp.GetRequiredService<IOptions<RelayOptions>>().Value.Slack;
            http.BaseAddress = new Uri("https://slack.com/api/");
            if (!string.IsNullOrWhiteSpace(slack.BotToken))
                http.DefaultRequestHeaders.Authorization = new("Bearer", slack.BotToken);
        });

        // Short requests to the gateway use the factory: /v1/status, /v1/chats, images through /v1/media, and sending
        // (a POST, which resilience does not send again).
        builder.Services.AddHttpClient<GatewayStatusClient>(ConfigureGateway);
        builder.Services.AddHttpClient<GatewayMediaClient>(ConfigureGateway);
        builder.Services.AddHttpClient<GatewaySendClient>(ConfigureGateway);

        builder.Services.AddSingleton<MessageLinks>();
        builder.Services.AddSingleton<SlackBotIdentity>();
        builder.Services.AddSingleton<TeamsAccount>();
        builder.Services.AddSingleton<SendTracker>();
        builder.Services.AddHostedService<RelayWorker>();

        // Sending from Slack to Teams (ADR 0012): without Relay:Slack:AppToken Socket Mode does not connect, and the
        // rest works as usual.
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
