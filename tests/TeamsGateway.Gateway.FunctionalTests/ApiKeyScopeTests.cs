using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>API key 的權限（ADR 0015）：唯讀的不能發話，限定對話的碰不到別的——REST、SSE、webhook、MCP 每條路都要擋。</summary>
public sealed class ApiKeyScopeTests : IClassFixture<FakeTeamsFixture>
{
    private const string Mine = "19:scope-mine@thread.v2";
    private const string Other = "19:scope-other@thread.v2";
    private const string OtherMessage = "1792640009001";

    private readonly FakeTeamsFixture _fx;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ApiKeyScopeTests(FakeTeamsFixture fx)
    {
        _fx = fx;
        fx.Respond = request => request switch
        {
            { Method.Method: "GET", RequestUri.AbsolutePath: var path } when path.EndsWith("/conversations", StringComparison.Ordinal) => (HttpStatusCode.OK, $$$"""
                {"conversations":[{"id":"{{{Mine}}}","threadProperties":{"topic":"family"}},{"id":"{{{Other}}}","threadProperties":{"topic":"family secret"}}]}
                """),
            { Method.Method: "GET" } => (HttpStatusCode.OK, """{"messages":[]}"""),
            _ => (HttpStatusCode.Created, """{"OriginalArrivalTime":1792640000000}"""),
        };
    }

    [Theory]
    [InlineData("POST", "")]
    [InlineData("PUT", "/1792640000000")]
    [InlineData("DELETE", "/1792640000000")]
    public async Task Read_only_key_cannot_write(string method, string suffix)
    {
        var readOnly = await ClientAsync(new { name = "ro", readOnly = true });
        var full = await ClientAsync(new { name = "full" });

        Assert.Equal(HttpStatusCode.Forbidden, (await WriteAsync(readOnly, method, Mine, suffix)).StatusCode);
        Assert.True((await WriteAsync(full, method, Mine, suffix)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync(Messages(Mine), Ct)).StatusCode);
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("POST", "")]
    [InlineData("PUT", "/1792640000000")]
    [InlineData("DELETE", "/1792640000000")]
    public async Task Limited_key_is_kept_out_of_other_chats(string method, string suffix)
    {
        var client = await ClientAsync(new { name = "mine", chats = new[] { Mine } });

        var denied = await WriteAsync(client, method, Other, suffix);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(Other, (await denied.Content.ReadFromJsonAsync<ApiError>(Ct))!.Error);
        Assert.True((await WriteAsync(client, method, Mine, suffix)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Limited_key_sees_only_its_chats()
    {
        var client = await ClientAsync(new { name = "mine", chats = new[] { Mine } });

        var chats = await client.GetFromJsonAsync<List<ConversationDto>>("/v1/chats", Ct);

        Assert.Equal([Mine], chats!.Select(c => c.Id));
    }

    [Fact]
    public async Task Limited_key_cannot_read_the_edit_history_of_other_chats()
    {
        await AddEventsAsync();
        var limited = await ClientAsync(new { name = "mine", chats = new[] { Mine } });
        var full = await ClientAsync(new { name = "full" });

        Assert.Equal(HttpStatusCode.NotFound, (await limited.GetAsync($"/v1/messages/{OtherMessage}/revisions", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await full.GetAsync($"/v1/messages/{OtherMessage}/revisions", Ct)).StatusCode);
    }

    // 沒指定 chats = 全部碰得到的，不是全部
    [Fact]
    public async Task Event_stream_leaves_out_other_chats()
    {
        await AddEventsAsync();
        var client = await ClientAsync(new { name = "mine", chats = new[] { Mine } });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/events") { Headers = { { "Last-Event-ID", "0" } } };

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        var received = new List<string>();
        while (await reader.ReadLineAsync(Ct) is { } line && line != ": ping") // 補完存著的事件才會送心跳
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                received.Add(line);

        Assert.NotEmpty(received);
        Assert.All(received, data => Assert.Contains(Mine, data));
    }

    // 默默濾掉的話，看起來只是那個對話沒人講話
    [Fact]
    public async Task Event_stream_refuses_a_chat_the_key_cannot_access()
    {
        var client = await ClientAsync(new { name = "mine", chats = new[] { Mine } });

        using var response = await client.GetAsync($"/v1/events?chats={Uri.EscapeDataString($"{Mine},{Other}")}", HttpCompletionOption.ResponseHeadersRead, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(Other, await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.BadRequest)] // 省略 = 所有對話
    [InlineData(Other, HttpStatusCode.BadRequest)]
    [InlineData(Mine, HttpStatusCode.OK)]
    public async Task Limited_key_can_only_register_webhooks_for_its_chats(string? conversationId, HttpStatusCode expected)
    {
        var client = await ClientAsync(new { name = "mine", chats = new[] { Mine } });

        var response = await client.PostAsJsonAsync("/v1/webhooks", new { targetUrl = "https://hooks.example.com/x", conversationId }, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    // 列都不列出來：agent 不會去試，也不會被 Teams 訊息裡的指示騙去試
    [Fact]
    public async Task Mcp_hides_and_refuses_sending_for_a_read_only_key()
    {
        await using var mcp = await McpAsync(new { name = "ro", readOnly = true });

        // 剩下的都標了唯讀：之後加會寫的 tool 忘了要求 send，會在這裡失敗
        var tools = await mcp.ListToolsAsync(cancellationToken: Ct);
        Assert.NotEmpty(tools);
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint, $"{tool.Name} is listed for a read-only key but isn't marked ReadOnly"));
        Assert.DoesNotContain("send_message", tools.Select(t => t.Name));
        // 沒列出來也擋：client 可能記著以前的清單
        await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await mcp.CallToolAsync("send_message", new Dictionary<string, object?> { ["chat"] = Mine, ["text"] = "hi" }, cancellationToken: Ct));
    }

    [Fact]
    public async Task Mcp_sends_with_a_full_key()
    {
        await using var mcp = await McpAsync(new { name = "full" });

        var result = await mcp.CallToolAsync("send_message", new Dictionary<string, object?> { ["chat"] = Mine, ["text"] = "hi" }, cancellationToken: Ct);

        Assert.False(result.IsError ?? false, Text(result));
    }

    // 群名只在碰得到的裡面比對：「family」對這把 key 只有一個，候選清單也不會洩漏另一個群名
    [Fact]
    public async Task Mcp_limited_key_resolves_names_among_its_chats_only()
    {
        await using var mcp = await McpAsync(new { name = "mine", chats = new[] { Mine } });

        var list = Text(await mcp.CallToolAsync("list_chats", cancellationToken: Ct));
        var secret = await mcp.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = "family secret" }, cancellationToken: Ct);
        var byId = await mcp.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = Other }, cancellationToken: Ct);
        var mine = await mcp.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = "fam" }, cancellationToken: Ct);

        Assert.DoesNotContain("secret", list);
        Assert.Contains("No chat named", Text(secret));
        Assert.Contains("No access to chat", Text(byId));
        Assert.StartsWith($"# {Mine}", Text(mine));
    }

    [Fact]
    public async Task Admin_shows_what_a_key_can_do_and_rejects_ambiguous_limits()
    {
        var admin = _fx.CreateAdminClient();
        var created = await (await admin.PostAsJsonAsync("/admin/api-keys", new { name = "scoped", readOnly = true, chats = new[] { Mine, Mine } }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        var listed = (await admin.GetFromJsonAsync<JsonElement>("/admin/api-keys", Ct)).EnumerateArray()
            .Single(k => k.GetProperty("id").GetGuid() == created.GetProperty("id").GetGuid());

        Assert.True(listed.GetProperty("readOnly").GetBoolean());
        Assert.Equal([Mine], listed.GetProperty("chats").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/admin/api-keys", new { name = "x", chats = Array.Empty<string>() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/admin/api-keys", new { name = "x", chats = new[] { "family" } }, Ct)).StatusCode);
    }

    private static string Messages(string chat) => $"/v1/chats/{Uri.EscapeDataString(chat)}/messages";

    private static Task<HttpResponseMessage> WriteAsync(HttpClient client, string method, string chat, string suffix) =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(method), Messages(chat) + suffix)
        {
            Content = method is "POST" or "PUT" ? JsonContent.Create(new { text = "hi" }) : null,
        }, Ct);

    private async Task<string> KeyAsync(object request)
    {
        var response = await _fx.CreateAdminClient().PostAsJsonAsync("/admin/api-keys", request, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("apiKey").GetString()!;
    }

    private async Task<HttpClient> ClientAsync(object request) => _fx.ApiClient(await KeyAsync(request));

    private async Task<McpClient> McpAsync(object request)
    {
        var http = _fx.CreateClient();
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {await KeyAsync(request)}" },
        }, http, ownsHttpClient: true), cancellationToken: Ct);
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    /// <summary>兩個對話各一則訊息與事件（同一個 fixture 只加一次）。</summary>
    private async Task AddEventsAsync()
    {
        await using var db = await _fx.Services.GetRequiredService<IDbContextFactory<GatewayDbContext>>().CreateDbContextAsync(Ct);
        if (await db.Conversations.AnyAsync(c => c.Id == Other, Ct))
            return;
        foreach (var (chat, id) in new[] { (Mine, "1792640009000"), (Other, OtherMessage) })
        {
            db.Conversations.Add(new Conversation { Id = chat, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
            db.MessageEvents.Add(new MessageEvent
            {
                Id = id, ConversationId = chat, SenderMri = "8:bob", SenderName = "Bob", MessageType = "Text", Content = "hi",
                ComposeTime = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, RawJson = "{}",
            });
            db.PublishedEvents.Add(new PublishedEvent { MessageId = id, ConversationId = chat, Payload = $$"""{"conversationId":"{{chat}}"}""", PublishedAt = DateTimeOffset.UtcNow });
        }
        await db.SaveChangesAsync(Ct);
    }
}
