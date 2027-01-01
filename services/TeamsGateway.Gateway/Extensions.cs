using TeamsGateway.Contracts;
using TeamsGateway.Gateway.ApiDocs;
using TeamsGateway.Gateway.Apis;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;
using TeamsGateway.Gateway.Mcp;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway;

/// <summary>
/// Puts all service registration and endpoint mapping in one place, to keep Program.cs very thin (eShop's
/// AddApplicationServices pattern).
/// Each folder's own registration is in its <c>*Extensions.cs</c>; here are only the settings that cross folders, and
/// the calls that join them.
/// </summary>
public static class Extensions
{
    public static void AddApplicationServices(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<GatewayOptions>().BindConfiguration("Gateway");

        // The minimal API's request / response JSON uses source-gen: the wire DTOs (Contracts) + the gateway's own
        // types.
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ContractsJsonContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(1, GatewayJsonContext.Default);
        });
        // For TypedResults.Problem's ProblemDetails: only AddProblemDetails adds the framework's own source-gen context
        // to the chain above.
        builder.Services.AddProblemDetails();

        builder.AddGatewayDatabase();
        builder.AddTeams();
        builder.AddGatewayAuth();
        builder.AddGatewayEvents();
        builder.AddGatewayFlows();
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
