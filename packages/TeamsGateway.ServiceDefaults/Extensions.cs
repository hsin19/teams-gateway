using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ServiceDiscovery;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Polly.Telemetry;

namespace Microsoft.Extensions.Hosting;

// What Aspire services share: service discovery, resilience, health checks, OpenTelemetry.
// See https://aka.ms/aspire/service-defaults
public static class Extensions
{
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";
    private const string VersionEndpointPath = "/version";

    /// <summary>
    /// The name of the per-attempt timeout in AddStandardResilienceHandler (the last part of the log's Source).
    /// </summary>
    private const string AttemptTimeoutStrategy = "Standard-AttemptTimeout";

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler(options => options.Retry.DisableForUnsafeHttpMethods());

            http.AddServiceDiscovery();
        });

        // Polly logs every timeout as an error. A timed-out attempt is usually retried, so it becomes a warning; a
        // timeout of the whole request (retries did not save it) stays an error.
        // Requests that are not retried, such as POST, pass the timeout straight to the caller, which decides how
        // serious it is.
        builder.Services.Configure<TelemetryOptions>(options => options.SeverityProvider = args =>
            args.Source.StrategyName == AttemptTimeoutStrategy && args.Event.Severity > ResilienceEventSeverity.Warning
                ? ResilienceEventSeverity.Warning
                : args.Event.Severity);

        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            // Every trace, metric and log carries the version, so Grafana can tell behavior before and after an upgrade
            // apart.
            .ConfigureResource(resource => resource.AddAttributes([new("service.version", AppVersion.Value)]))
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    // HttpClient's connection duration has the peer's IP by default (network.peer.address). Microsoft's
                    // and Slack's IPs keep changing, and the SDK keeps sending every combination seen since startup, so
                    // the series grow for as long as the service runs: drop the IP, keep the host name.
                    // TagKeys is an allow list, so it also blocks tags .NET adds to it later; add the ones you want.
                    // http.client.open_connections has the IP too, but can stay: it is observable and only reports the
                    // connections open now, so it does not pile up. Without the IP, connections to different IPs of one
                    // host could overwrite each other and be undercounted.
                    .AddView("http.client.connection.duration", new MetricStreamConfiguration
                    {
                        TagKeys = ["network.protocol.version", "server.address", "server.port", "url.scheme"],
                    });
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(tracing =>
                        // No traces for health check requests.
                        tracing.Filter = context =>
                            !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                            && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath)
                    )
                    .AddHttpClientInstrumentation();
            });

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    private static TBuilder AddOpenTelemetryExporters<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // The default liveness check: the app is alive as long as it responds.
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Aspire's template maps these only in Development, because a custom response writer may leak details
        // (https://aka.ms/aspire/healthchecks).
        // This uses the default writer, which only says Healthy / Unhealthy, so production has them too. Otherwise the
        // container healthcheck could only request /, and the registered checks, such as the database's, would do
        // nothing.

        // /health: every check passes, so it has started and can take traffic.
        app.MapHealthChecks(HealthEndpointPath);

        // /alive: only the checks tagged live, to tell that the app is still alive.
        app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        });

        // The version as plain text (for example 0.3.0+33be044), no key needed: deployments and the E2E tests use it to
        // see which version is running.
        // Uses the RequestDelegate overload of MapGet: a library has no request delegate generator, and the lambda
        // overload is not safe under AOT (the relay).
        app.MapGet(VersionEndpointPath, context => context.Response.WriteAsync(AppVersion.Value)).ExcludeFromDescription();

        return app;
    }
}
