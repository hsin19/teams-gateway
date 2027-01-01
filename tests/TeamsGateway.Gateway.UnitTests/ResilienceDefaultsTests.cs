using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>The resilience ServiceDefaults gives every HttpClient: GET is retried, POST isn't (so nothing is sent / posted twice).</summary>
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

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode); // 503 the first time, 200 after the retry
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
            options.Retry.MaxRetryAttempts = 1000; // more retries than can be used up, so the whole request is sure to time out first
        });
        builder.Services.AddHttpClient("test").ConfigurePrimaryHttpMessageHandler(() => new NeverResponds());
        await using var provider = builder.Services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("test");

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("http://example.test/read", TestContext.Current.CancellationToken));

        // Both must really have occurred: if Polly renames its strategies this fails, instead of silently going back to error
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

    /// <summary>503 the first time, then 200.</summary>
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

    /// <summary>Collects Polly's OnTimeout, to see at which level each layer's timeout is logged.</summary>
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
