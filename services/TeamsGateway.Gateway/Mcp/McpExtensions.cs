using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Mcp;

public static class McpExtensions
{
    /// <summary>
    /// The JSON of MCP tools: contract types that are returned use Contracts' source-gen, the rest (parameters, the MCP
    /// protocol itself) the SDK's defaults.
    /// </summary>
    private static readonly JsonSerializerOptions McpToolJson = new(McpJsonUtilities.DefaultOptions)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ContractsJsonContext.Default, McpJsonUtilities.DefaultOptions.TypeInfoResolver),
    };

    /// <summary>
    /// MCP: reading / sending are plain functions, offered as MCP tools to any MCP client (see
    /// <see cref="TeamsTools"/>).
    /// The tool type is named explicitly, without scanning the assembly (WithToolsFromAssembly relies on reflection,
    /// which finds nothing under trim / AOT).
    /// </summary>
    public static void AddGatewayMcp(this IHostApplicationBuilder builder) =>
        // AddAuthorizationFilters: only with it does [Authorize] on a tool have an effect; tools without permission are
        // not even listed.
        builder.Services.AddMcpServer().WithHttpTransport().AddAuthorizationFilters().WithTools<TeamsTools>(McpToolJson);
}
