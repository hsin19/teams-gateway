using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>ServiceDefaults' metrics: HttpClient's connection duration doesn't carry the peer's IP.</summary>
public class TelemetryDefaultsTests
{
    // Peers' IPs keep changing (Microsoft, Slack), so series that carry them grow without limit the longer the service runs.
    // Uses a real socket: System.Net.Http only records the connection duration when a connection really closes, and TestServer has no sockets.
    // This also catches a misspelled instrument name: when a View matches no instrument, the SDK reports nothing and it silently has no effect
    [Fact]
    public async Task Http_client_connection_duration_keeps_server_address_but_not_peer_address()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartServer(ct);

        var exported = new List<ExportedPoint>();
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        builder.Services.AddOpenTelemetry().WithMetrics(metrics =>
            metrics.AddReader(new BaseExportingMetricReader(new CollectingExporter(exported))));
        using var host = builder.Build();
        await host.StartAsync(ct);

        // A handler of its own: disposing it closes the connection, and http.client.connection.duration is only recorded then
        using (var client = new HttpClient())
        {
            using var response = await client.GetAsync(server.Urls.First(), ct);
            response.EnsureSuccessStatusCode();
        }

        Assert.True(host.Services.GetRequiredService<MeterProvider>().ForceFlush());

        var points = exported.Where(p => p.Metric == "http.client.connection.duration").ToList();
        Assert.NotEmpty(points);
        Assert.All(points, p =>
        {
            Assert.Contains("server.address", p.TagKeys);
            Assert.DoesNotContain("network.peer.address", p.TagKeys);
        });
    }

    private static async Task<WebApplication> StartServer(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(context => context.Response.WriteAsync("ok", context.RequestAborted));
        await app.StartAsync(ct);
        return app;
    }

    private sealed record ExportedPoint(string Metric, string[] TagKeys);

    private sealed class CollectingExporter(List<ExportedPoint> exported) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var keys = new List<string>();
                    foreach (var tag in point.Tags)
                        keys.Add(tag.Key);
                    exported.Add(new ExportedPoint(metric.Name, [.. keys]));
                }
            }

            return ExportResult.Success;
        }
    }
}
