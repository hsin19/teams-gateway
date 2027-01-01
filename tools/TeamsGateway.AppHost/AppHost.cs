using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// Local development only: starts the gateway and slack-relay and connects them to the Aspire dashboard (logs, traces, metrics).
// Production uses the images CI builds (see README, "Deployment"), not the AppHost.

// Local secrets and settings go in this project's appsettings.Local.json (gitignored); the keys are the flat environment variable names the services read.
// Everything WithLocalEnv / WithLocalEnvPrefix passes on below is an environment variable production has to set too.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true);

// Left alone, DataDir defaults to .data under the content root (the gateway's project folder), apart from the one in the repo root
var dataDir = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", ".data"));

var gateway = builder.AddDotnetProject("gateway", "../../services/TeamsGateway.Gateway/TeamsGateway.Gateway.csproj")
    .WithLocalEnv("Gateway__AdminToken")
    .WithLocalEnv("Gateway__Database__Provider")
    .WithEnvironment("Gateway__DataDir", dataDir)
    .WithHttpHealthCheck("/health", endpointName: "http");

// The DB defaults to SQLite (gateway.db in DataDir). With Gateway__Database__Provider=Postgres in appsettings.Local.json a
// Postgres container starts instead (needs Docker), and ConnectionStrings__gateway passes its connection string. The data is in a named volume, so it survives an AppHost restart
if (string.Equals(builder.Configuration["Gateway__Database__Provider"], "Postgres", StringComparison.OrdinalIgnoreCase))
{
    var database = builder.AddPostgres("postgres").WithDataVolume().AddDatabase("gateway-db", databaseName: "gateway");
    gateway.WithReference(database, connectionName: "gateway").WaitFor(database);
}

// Routes is a list, flattened to Relay__Slack__Routes__<i>__Chat / __<i>__Channel; Senders is one too (Relay__Slack__Senders__<i>)
builder.AddDotnetProject("slack-relay", "../../services/TeamsGateway.SlackRelay/TeamsGateway.SlackRelay.csproj")
    .WithEnvironment("Relay__Gateway__BaseUrl", gateway.GetEndpoint("http"))
    .WithLocalEnv("Relay__Gateway__ApiKey")
    .WithLocalEnv("Relay__Slack__BotToken")
    .WithLocalEnv("Relay__Slack__DefaultChannel")
    .WithLocalEnvPrefix("Relay__Slack__Routes__")
    .WithLocalEnv("Relay__Slack__AppToken")
    .WithLocalEnvPrefix("Relay__Slack__Senders__")
    .WithLocalEnv("Relay__Slack__SentEmoji")
    .WithHttpHealthCheck("/health", endpointName: "http")
    .WaitFor(gateway);

builder.Build().Run();

internal static class LocalEnvExtensions
{
    /// <summary>
    /// Passes the key of the same name in appsettings.Local.json to the service as an environment variable. If it is not set, nothing is passed and the service handles the missing value
    /// (without an admin token the gateway turns /admin off; without a token the relay logs an error and doesn't start), so it also starts before the first bootstrap, when there is no API key yet.
    /// </summary>
    public static IResourceBuilder<T> WithLocalEnv<T>(this IResourceBuilder<T> resource, string name)
        where T : IResourceWithEnvironment
    {
        var value = resource.ApplicationBuilder.Configuration[name];
        return value is null ? resource : resource.WithEnvironment(name, value);
    }

    /// <summary>Like <see cref="WithLocalEnv{T}"/>, for every key that starts with <paramref name="prefix"/> (a flattened list's <c>__0__</c>, <c>__1__</c>…).</summary>
    public static IResourceBuilder<T> WithLocalEnvPrefix<T>(this IResourceBuilder<T> resource, string prefix)
        where T : IResourceWithEnvironment
    {
        foreach (var (key, value) in resource.ApplicationBuilder.Configuration.AsEnumerable())
        {
            if (value is not null && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                resource.WithEnvironment(key, value);
            }
        }
        return resource;
    }
}
