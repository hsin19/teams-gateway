using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>
/// Runs the whole gateway in a test host and calls it over real HTTP, with its data in a temporary folder (or the Postgres of <see cref="TestDatabase"/>) and the background services that connect to Teams turned off.
/// It tests our own wiring (auth / routing / EF / serialization); reads and sends that reach chatsvc are left to the E2E canary.
/// </summary>
public class GatewayAppFixture : WebApplicationFactory<Program>
{
    public string AdminToken { get; } = "func-admin-" + Guid.NewGuid().ToString("N");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "tgw-func-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Data (SQLite + the DataProtection key) goes in a temporary folder, away from the real .data
        builder.UseSetting("Gateway:DataDir", _dataDir);
        if (TestDatabase.PostgresConnectionString is { } server)
        {
            // GATEWAY_TEST_DB=postgres: one database per fixture on the shared Postgres server (migrations create it), so parallel runs don't disturb each other
            var database = new NpgsqlConnectionStringBuilder(server) { Database = "tgw_func_" + Guid.NewGuid().ToString("N") };
            builder.UseSetting("Gateway:Database:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:gateway", database.ConnectionString);
        }
        builder.UseSetting("Gateway:AdminToken", AdminToken);
        builder.UseSetting("Gateway:SseHeartbeatSeconds", "1"); // so the heartbeat and revocation tests don't wait 20 seconds

        builder.ConfigureTestServices(services =>
        {
            // These connect to Teams in the background (Trouter, history backfill, slow sync, polling), which functional tests don't want
            RemoveHostedService<TrouterBackgroundService>(services);
            RemoveHostedService<StartupBackfillService>(services);
            RemoveHostedService<ReconcileService>(services);
            RemoveHostedService<PollService>(services);

            // Simulates AOT: takes reflection out of the API's JSON and leaves only the source-gen context.
            // An endpoint's request / response type that isn't registered in it fails right away, instead of only after a real AOT publish
            services.PostConfigure<JsonOptions>(options =>
            {
                foreach (var reflection in options.SerializerOptions.TypeInfoResolverChain.OfType<DefaultJsonTypeInfoResolver>().ToList())
                    options.SerializerOptions.TypeInfoResolverChain.Remove(reflection);
            });
        });

        ConfigureGateway(builder);
    }

    /// <summary>Lets a subclass change the default settings (a later UseSetting overrides an earlier one), to test other combinations of admin settings.</summary>
    protected virtual void ConfigureGateway(IWebHostBuilder builder)
    {
    }

    /// <summary>A client with the admin token.</summary>
    public HttpClient CreateAdminClient()
    {
        var admin = CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Token", AdminToken);
        return admin;
    }

    /// <summary>Creates a real key through the admin endpoint (which also checks that the admin happy path returns the plain apiKey).</summary>
    public async Task<(Guid Id, string ApiKey)> CreateApiKeyAsync(CancellationToken ct)
    {
        var resp = await CreateAdminClient().PostAsJsonAsync("/admin/api-keys", new { name = "func" }, ct);
        resp.EnsureSuccessStatusCode();
        var created = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return (created.GetProperty("id").GetGuid(), created.GetProperty("apiKey").GetString()!);
    }

    /// <summary>A client with a new key.</summary>
    public async Task<HttpClient> CreateApiClientAsync(CancellationToken ct) => ApiClient((await CreateApiKeyAsync(ct)).ApiKey);

    public HttpClient ApiClient(string apiKey)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static void RemoveHostedService<T>(IServiceCollection services) where T : IHostedService
    {
        var descriptor = services.FirstOrDefault(s =>
            s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(T));
        if (descriptor is not null)
            services.Remove(descriptor);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_dataDir))
            try { Directory.Delete(_dataDir, recursive: true); } catch { /* a temporary folder: no matter if it can't be removed */ }
    }
}
