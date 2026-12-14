using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>ServiceDefaults 的 metrics：HttpClient 的連線時長不帶對方 IP。</summary>
public class TelemetryDefaultsTests
{
    // 對方 IP 會一直換（Microsoft、Slack），帶著它的 series 隨服務跑的時間無限長。
    // 打真的 socket：System.Net.Http 只在真的關掉連線時記連線時長，TestServer 不走 socket。
    // 也順便擋住 instrument 名稱打錯：View 對不到 instrument 時 SDK 不會報錯，只會默默沒作用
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

        // 自己的 handler：dispose 時關掉連線，http.client.connection.duration 在連線關掉時才記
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
