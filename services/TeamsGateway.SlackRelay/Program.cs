using TeamsGateway.SlackRelay;

try
{
    // It is a worker, and only has HTTP for ServiceDefaults' MapDefaultEndpoints (/health, /alive, /version), without
    // other endpoints.
    var builder = WebApplication.CreateBuilder(args);

    // Settings of one deployment (Routes and other mappings that stay out of the repo); gitignored, optional.
    builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

    builder.AddServiceDefaults();
    builder.AddRelayServices();

    var app = builder.Build();
    app.MapDefaultEndpoints();
    app.Run();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Console.Error.WriteLine($"relay terminated by an unhandled exception: {ex}");
    return 1;
}
