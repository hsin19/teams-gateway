using TeamsGateway.Contracts;
using TeamsGateway.Gateway.ApiDocs;
using TeamsGateway.Gateway.Apis;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Mcp;
using TeamsGateway.Gateway.Sync;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway;

/// <summary>
/// 把所有服務註冊與端點對應收在一處，讓 Program.cs 保持極薄（eShop 的 AddApplicationServices pattern）。
/// 每個資料夾自己的註冊在它的 <c>*Extensions.cs</c>；這裡只放跨資料夾的設定，其餘就是把它們串起來。
/// </summary>
public static class Extensions
{
    public static void AddApplicationServices(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<GatewayOptions>().BindConfiguration("Gateway");

        // minimal API 的 request / response JSON 走 source-gen：wire DTO（Contracts）+ gateway 自己的型別
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ContractsJsonContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(1, GatewayJsonContext.Default);
        });
        // TypedResults.Problem 的 ProblemDetails：AddProblemDetails 才會把框架自己的 source-gen context 串進上面那條鏈
        builder.Services.AddProblemDetails();

        // 自訂 metrics（推播可靠度），跟 ServiceDefaults 的 OpenTelemetry 一起匯出
        builder.Services.AddSingleton<GatewayMetrics>();
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(GatewayMetrics.MeterName));

        builder.AddGatewayDatabase();
        builder.AddTeams();
        builder.AddGatewayAuth();
        builder.AddGatewayEvents();
        builder.AddGatewaySync();
        builder.AddGatewayMcp();
        builder.AddGatewayApiDocs();
    }

    public static async Task UseApplicationAsync(this WebApplication app)
    {
        await app.Services.MigrateGatewayDatabaseAsync();

        app.UseGatewayAuth();
        app.UsePublicDocsCache();

        app.MapDefaultEndpoints();
        app.MapAdminApi();
        app.MapChatsApi();
        app.MapEventsApi();
        app.MapWebhooksApi();
        app.MapMcp("/mcp").RequireAuthorization(GatewayRoles.Api);
        app.MapGatewayApiDocs();
    }
}
