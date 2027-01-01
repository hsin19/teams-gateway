using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>/mcp over HTTP: connects with the SDK's MCP client, lists the tools and calls them. Now that tools are registered explicitly (no assembly scan), none may be missing, and their parameter schemas have to be generated.</summary>
public sealed class McpTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Fact]
    public async Task Lists_tools_with_parameter_schemas()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);

        Assert.Equal(["delete_message", "edit_message", "get_attachments", "list_chats", "read_messages", "search_messages", "send_message"], tools.Select(t => t.Name).Order());
        var send = tools.Single(t => t.Name == "send_message");
        var properties = send.JsonSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("chat", out _));
        Assert.True(properties.TryGetProperty("text", out _));
        var read = tools.Single(t => t.Name == "read_messages").JsonSchema.GetProperty("properties");
        Assert.True(read.TryGetProperty("since", out _));
        Assert.True(read.TryGetProperty("until", out _));
    }

    // The SDK only passes the message of an McpException to the client, and any other exception becomes one generic error: when messages are read before cookies are imported, the agent has to see why it fails
    [Fact]
    public async Task Tool_errors_tell_the_client_why()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConnectAsync(ct);

        var result = await client.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = "19:none@thread.v2" }, cancellationToken: ct);

        Assert.True(result.IsError);
        Assert.Contains("No login cookie imported yet", Text(result));
    }

    // Send JSON: a request with the wrong content type gets 415 while the endpoint is chosen, before authorization, so the key wouldn't be tested
    [Fact]
    public async Task Requires_api_key()
    {
        var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var resp = await fx.CreateClient().PostAsync("/mcp", body, TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    private async Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        var (_, apiKey) = await fx.CreateApiKeyAsync(ct);
        var http = fx.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {apiKey}" },
        }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: ct);
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
