using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Mcp;

public static class McpExtensions
{
    /// <summary>MCP tool 的 JSON：回傳的 contract 型別走 Contracts 的 source-gen，其餘（參數、MCP 協定本身）照 SDK 預設。</summary>
    private static readonly JsonSerializerOptions McpToolJson = new(McpJsonUtilities.DefaultOptions)
    {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ContractsJsonContext.Default, McpJsonUtilities.DefaultOptions.TypeInfoResolver),
    };

    /// <summary>
    /// MCP：讀 / 發是純 function，開成 MCP tool 給任何 MCP client 用（見 <see cref="TeamsTools"/>）。
    /// 明確列出 tool 型別，不掃 assembly（WithToolsFromAssembly 靠 reflection，trim / AOT 下拿不到）。
    /// </summary>
    public static void AddGatewayMcp(this IHostApplicationBuilder builder) =>
        // AddAuthorizationFilters：tool 上的 [Authorize] 才有作用，沒權限的 tool 連列都不列出來
        builder.Services.AddMcpServer().WithHttpTransport().AddAuthorizationFilters().WithTools<TeamsTools>(McpToolJson);
}
