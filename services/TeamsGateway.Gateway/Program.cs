using TeamsGateway.Gateway;

// HostAbortedException 是 WebApplicationFactory 拿到 host 後用來中止 Main 的，要放它過去。
try
{
    var builder = WebApplication.CreateBuilder(args);

    // Aspire ServiceDefaults：OpenTelemetry、health check、HTTP resilience、service discovery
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

// 讓 functional test 的 WebApplicationFactory<Program> 參照得到
public sealed partial class Program;
