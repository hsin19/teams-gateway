using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>ServiceDefaults 對所有 HttpClient 套的 resilience：GET 重試，POST 不重試（避免重複發話 / 貼文）。</summary>
public class ResilienceDefaultsTests
{
    [Fact]
    public async Task Post_is_not_retried_on_server_error()
    {
        var (client, handler) = Build();

        using var resp = await client.PostAsync("http://example.test/send", new StringContent("hi"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Get_is_still_retried()
    {
        var (client, handler) = Build();

        using var resp = await client.GetAsync("http://example.test/read", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode); // 第一次 503、重試後 200
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Attempt_timeout_is_a_warning_and_total_timeout_is_an_error()
    {
        var logs = new TimeoutLogs();
        var builder = Host.CreateApplicationBuilder();
        builder.AddServiceDefaults();
        builder.Logging.AddProvider(logs);
        builder.Services.ConfigureAll<HttpStandardResilienceOptions>(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromMilliseconds(40);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromMilliseconds(200);
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.MaxRetryAttempts = 1000; // 重試次數用不完，一定是整個請求先逾時
        });
        builder.Services.AddHttpClient("test").ConfigurePrimaryHttpMessageHandler(() => new NeverResponds());
        await using var provider = builder.Services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("test");

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("http://example.test/read", TestContext.Current.CancellationToken));

        // 兩種都要真的出現過：Polly 改了策略名稱的話，這裡會失敗，不會默默變回 error
        Assert.Equal([LogLevel.Warning], logs.LevelsOf("Standard-AttemptTimeout"));
        Assert.Equal([LogLevel.Error], logs.LevelsOf("Standard-TotalRequestTimeout"));
    }

    private static (HttpClient Client, FailOnce Handler) Build()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddServiceDefaults();
        var handler = new FailOnce();
        builder.Services.AddHttpClient("test").ConfigurePrimaryHttpMessageHandler(() => handler);
        var provider = builder.Services.BuildServiceProvider();
        return (provider.GetRequiredService<IHttpClientFactory>().CreateClient("test"), handler);
    }

    /// <summary>第一次回 503，之後回 200。</summary>
    private sealed class FailOnce : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(++Calls == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
    }

    private sealed class NeverResponds : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    /// <summary>收下 Polly 的 OnTimeout，看哪一層逾時記成什麼等級。</summary>
    private sealed class TimeoutLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public LogLevel[] LevelsOf(string strategy) =>
            [.. _entries.Where(e => e.Message.Contains(strategy, StringComparison.Ordinal)).Select(e => e.Level).Distinct()];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("'OnTimeout'", StringComparison.Ordinal))
                _entries.Enqueue((logLevel, message));
        }

        public void Dispose() { }
    }
}
