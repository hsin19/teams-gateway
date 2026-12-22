using TeamsGateway.SlackRelay;

try
{
    // 是 worker，開 HTTP 只為了 ServiceDefaults 的 MapDefaultEndpoints（/health、/alive、/version），沒有別的端點
    var builder = WebApplication.CreateBuilder(args);

    // 部署專屬設定（Routes 等不進 repo 的對照）；gitignored，可選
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
