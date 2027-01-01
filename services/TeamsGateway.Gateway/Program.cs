using TeamsGateway.Gateway;

// WebApplicationFactory throws HostAbortedException to stop Main once it has the host; let it through.
try
{
    var builder = WebApplication.CreateBuilder(args);

    // Aspire ServiceDefaults: OpenTelemetry, health checks, HTTP resilience, service discovery.
    builder.AddServiceDefaults();
    builder.AddApplicationServices();

    var app = builder.Build();

    await app.UseApplicationAsync();

    app.Run();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Console.Error.WriteLine($"gateway terminated by an unhandled exception: {ex}");
    return 1;
}

// So that the functional tests' WebApplicationFactory<Program> can reference it.
public sealed partial class Program;
