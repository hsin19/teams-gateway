using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>API key 的權限（ADR 0015）：唯讀的不能發話，限定對話的碰不到別的——REST、SSE、webhook、MCP 每條路都要擋。</summary>
public sealed class ApiKeyScopeTests : IClassFixture<FakeTeamsFixture>
{
    private const string Mine = "19:scope-mine@thread.v2";
    private const string Other = "19:scope-other@thread.v2";
    private const string MineMessage = "1792640009000";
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

    // 忘了 RequireAuthorization 的端點誰都能打：不用登入的要列在這裡，會改 Teams 訊息的還要 send
    [Fact]
    public void Every_endpoint_requires_the_role_for_its_path()
    {
        string[] open = ["/", "/health", "/alive", "/version"];
        var wrong = Endpoints().Where(e =>
        {
            var path = e.Endpoint.RoutePattern.RawText!;
            string[] expected = path.StartsWith("/admin/", StringComparison.Ordinal) ? [GatewayRoles.Admin]
                : path.StartsWith("/v1/chats/", StringComparison.Ordinal) && e.Method != "GET" ? [GatewayRoles.Api, GatewayRoles.Send]
                : path.StartsWith("/v1/", StringComparison.Ordinal) || path.StartsWith("/mcp", StringComparison.Ordinal) ? [GatewayRoles.Api]
                : [];
            var anonymous = e.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            var isOpen = open.Contains(path) || path.StartsWith("/openapi/", StringComparison.Ordinal) || path.StartsWith("/scalar", StringComparison.Ordinal);
            var roles = e.Endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy);
            return expected.Length == 0 ? !isOpen : anonymous || !roles.Order().SequenceEqual(expected);
        }).Select(e => e.Name).ToList();

        Assert.True(wrong.Count == 0, "Wrong or missing RequireAuthorization:\n" + string.Join('\n', wrong));
    }

    // 每個 REST 端點都用「只能碰 Mine」的 key 去拿 Other 的東西：之後加的端點會在 Probes 失敗，要想過怎麼擋才寫得進去。
    // 不限的 key 打同樣的請求要成功：不然只是請求本身寫錯，測不到有沒有擋
    [Fact]
    public async Task Limited_key_is_kept_out_of_other_chats_by_every_endpoint()
    {
        await AddEventsAsync();
        var limited = await ClientAsync(new { name = "mine", chats = new[] { Mine } });
        var full = await ClientAsync(new { name = "full" });
        var hook = await (await full.PostAsJsonAsync("/v1/webhooks", new { targetUrl = "https://hooks.example.com/x", conversationId = Other }, Ct))
            .Content.ReadFromJsonAsync<WebhookDto>(Ct);

        var endpoints = Endpoints().Where(e => e.Endpoint.RoutePattern.RawText!.StartsWith("/v1/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(endpoints);
        var problems = new List<string>();
        foreach (var endpoint in endpoints)
            foreach (var (url, body, expected) in Probes(endpoint.Name, hook!.Id))
            {
                var (status, text) = await ProbeAsync(limited, endpoint.Method, url, body);
                var (allowed, visible) = await ProbeAsync(full, endpoint.Method, url, body);

                if (status != expected)
                    problems.Add($"{endpoint.Method} {url} returned {status}, expected {expected}");
                if ((int)allowed is < 200 or >= 300)
                    problems.Add($"{endpoint.Method} {url} returned {allowed} for an unlimited key: the probe itself is wrong");
                // 沒擋下來、只是濾掉的：不限的 key 看得到 Other，這把要看不到
                if (expected == HttpStatusCode.OK && !visible.Contains(Other, StringComparison.Ordinal))
                    problems.Add($"{endpoint.Method} {url} has nothing from the other chat to hide: the probe itself is wrong");
                if (expected == HttpStatusCode.OK && text.Contains(Other, StringComparison.Ordinal))
                    problems.Add($"{endpoint.Method} {url} shows the other chat");
            }
        Assert.True(problems.Count == 0, string.Join('\n', problems)); // Assert.Empty 會截斷清單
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

    // 建 key 的 API 會擋空清單；真的存進去了也不能變成「不限」
    [Fact]
    public async Task Key_stored_with_an_empty_chat_list_can_access_nothing()
    {
        var (_, raw) = await _fx.Services.GetRequiredService<ApiKeyService>().CreateAsync("empty", chats: [], ct: Ct);
        var client = _fx.ApiClient(raw);

        Assert.Empty((await client.GetFromJsonAsync<List<ConversationDto>>("/v1/chats", Ct))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Messages(Mine), Ct)).StatusCode);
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

        var received = await ReplayAsync(client, lastEventId: "0");

        Assert.NotEmpty(received);
        Assert.All(received, data => Assert.Contains(Mine, data));
    }

    // 從那則之後補的話，補了多少就透露了別的對話有沒有這則、大約什麼時候：碰不到的要跟不存在一樣
    [Fact]
    public async Task Event_stream_does_not_reveal_whether_a_message_exists_in_other_chats()
    {
        await AddEventsAsync();
        var limited = await ClientAsync(new { name = "mine", chats = new[] { Mine } });
        var full = await ClientAsync(new { name = "full" });

        Assert.Empty(await ReplayAsync(limited, $"?afterMessage={OtherMessage}"));
        Assert.NotEmpty(await ReplayAsync(full, $"?afterMessage={OtherMessage}"));
        Assert.NotEmpty(await ReplayAsync(limited, $"?afterMessage={MineMessage}"));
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
    }

    // 沒列出來也擋：client 可能記著以前的清單
    [Theory]
    [InlineData("send_message")]
    [InlineData("edit_message")]
    [InlineData("delete_message")]
    public async Task Mcp_refuses_writing_with_a_read_only_key(string tool)
    {
        await using var mcp = await McpAsync(new { name = "ro", readOnly = true });

        await Assert.ThrowsAsync<McpProtocolException>(async () => await mcp.CallToolAsync(tool, Arguments(tool, Mine), cancellationToken: Ct));
    }

    // 每個 tool 都試一次：之後加的 tool 忘了檢查，會在 Arguments 或這裡失敗
    [Fact]
    public async Task Mcp_limited_key_is_kept_out_of_other_chats_by_every_tool()
    {
        await using var mcp = await McpAsync(new { name = "mine", chats = new[] { Mine } });

        foreach (var tool in (await mcp.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).Where(name => name != "list_chats"))
        {
            var result = await mcp.CallToolAsync(tool, Arguments(tool, Other), cancellationToken: Ct);

            Assert.True(result.IsError, tool);
            Assert.Contains("No access to chat", Text(result));
        }
    }

    [Fact]
    public async Task Mcp_search_covers_only_the_chats_the_key_can_access()
    {
        await AddEventsAsync();
        await using var limited = await McpAsync(new { name = "mine", chats = new[] { Mine } });
        await using var full = await McpAsync(new { name = "full" });
        var arguments = new Dictionary<string, object?> { ["query"] = "scoped" };

        var mine = Text(await limited.CallToolAsync("search_messages", arguments, cancellationToken: Ct));
        var all = Text(await full.CallToolAsync("search_messages", arguments, cancellationToken: Ct));

        Assert.Contains($"#{MineMessage}", mine);
        Assert.DoesNotContain($"#{OtherMessage}", mine);
        Assert.Contains($"#{OtherMessage}", all);
    }

    [Fact]
    public async Task Mcp_search_pages_with_before()
    {
        await AddEventsAsync();
        await using var mcp = await McpAsync(new { name = "full" });

        var first = Text(await mcp.CallToolAsync("search_messages", new Dictionary<string, object?> { ["query"] = "scoped", ["limit"] = 1 }, cancellationToken: Ct));
        var second = Text(await mcp.CallToolAsync("search_messages", new Dictionary<string, object?> { ["query"] = "scoped", ["before"] = OtherMessage }, cancellationToken: Ct));

        Assert.Contains($"# more: before={OtherMessage}", first);
        Assert.Contains($"#{MineMessage}", second);
        Assert.DoesNotContain($"#{OtherMessage}", second);
    }

    [Theory]
    [InlineData("before", "2026-12-01", "message id")] // 當成字串比的話會默默回到第一頁
    [InlineData("query", " ", "at least one word")]
    [InlineData("query", null, "at most 20")]
    public async Task Mcp_search_explains_bad_input(string argument, string? value, string reason)
    {
        await using var mcp = await McpAsync(new { name = "full" });
        var arguments = new Dictionary<string, object?> { ["query"] = "x" };
        arguments[argument] = value ?? string.Join(' ', Enumerable.Range(0, 1000));

        var result = await mcp.CallToolAsync("search_messages", arguments, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Contains(reason, Text(result));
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
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/admin/api-keys", new { name = "x", chats = new[] { Mine, null } }, Ct)).StatusCode);
    }

    /// <summary>實際註冊的端點，一個 method 一筆。</summary>
    private IEnumerable<(string Name, string Method, RouteEndpoint Endpoint)> Endpoints() =>
        from endpoint in _fx.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().Distinct()
        from method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"]
        select ($"{method} {endpoint.RoutePattern.RawText}", method, endpoint);

    /// <summary>怎麼用這個端點去拿 <see cref="Other"/> 的東西，以及只能碰 <see cref="Mine"/> 的 key 該得到什麼（OK = 結果裡沒有 Other）。</summary>
    private static IReadOnlyList<(string Url, object? Body, HttpStatusCode Expected)> Probes(string endpoint, Guid othersWebhook) => endpoint switch
    {
        // 跟對話無關；media 的網址看不出是哪個對話的（ADR 0015）
        "GET /v1/status" or "GET /v1/media" => [],
        "GET /v1/chats" => [("/v1/chats", null, HttpStatusCode.OK)],
        "GET /v1/chats/{id}/messages" => [(Messages(Other), null, HttpStatusCode.Forbidden)],
        "POST /v1/chats/{id}/messages" => [(Messages(Other), new { text = "hi" }, HttpStatusCode.Forbidden)],
        "PUT /v1/chats/{id}/messages/{messageId}" => [($"{Messages(Other)}/{OtherMessage}", new { text = "hi" }, HttpStatusCode.Forbidden)],
        "DELETE /v1/chats/{id}/messages/{messageId}" => [($"{Messages(Other)}/{OtherMessage}", null, HttpStatusCode.Forbidden)],
        "GET /v1/messages/search" =>
        [
            ("/v1/messages/search?q=scoped", null, HttpStatusCode.OK),
            ($"/v1/messages/search?q=scoped&chats={Uri.EscapeDataString(Other)}", null, HttpStatusCode.Forbidden),
        ],
        "GET /v1/messages/{messageId}/revisions" => [($"/v1/messages/{OtherMessage}/revisions", null, HttpStatusCode.NotFound)],
        // 沒指定 chats 的那條會一直開著，另外測（Event_stream_leaves_out_other_chats）
        "GET /v1/events" => [($"/v1/events?chats={Uri.EscapeDataString(Other)}", null, HttpStatusCode.Forbidden)],
        "GET /v1/webhooks/" => [("/v1/webhooks", null, HttpStatusCode.OK)],
        "POST /v1/webhooks/" => [("/v1/webhooks", new { targetUrl = "https://hooks.example.com/x", conversationId = Other }, HttpStatusCode.BadRequest)],
        "DELETE /v1/webhooks/{id:guid}" => [($"/v1/webhooks/{othersWebhook}", null, HttpStatusCode.NotFound)],
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, "New endpoint: say how a key limited to one chat could reach another chat through it, and what it gets instead"),
    };

    private static async Task<(HttpStatusCode Status, string Body)> ProbeAsync(HttpClient client, string method, string url, object? body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        var stream = response.Content.Headers.ContentType?.MediaType == "text/event-stream"; // 不會結束，讀不完
        return (response.StatusCode, stream ? "" : await response.Content.ReadAsStringAsync(Ct));
    }

    private static Dictionary<string, object?> Arguments(string tool, string chat) => tool switch
    {
        "read_messages" => new() { ["chat"] = chat },
        "search_messages" => new() { ["chat"] = chat, ["query"] = "hi" },
        "get_attachments" or "delete_message" => new() { ["chat"] = chat, ["message"] = OtherMessage },
        "send_message" => new() { ["chat"] = chat, ["text"] = "hi" },
        "edit_message" => new() { ["chat"] = chat, ["message"] = OtherMessage, ["text"] = "hi" },
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "New MCP tool: say how to call it here, so that the permission tests cover it"),
    };

    /// <summary>連上事件串流，收補送的事件，到第一次心跳為止（補完才會送心跳）。</summary>
    private static async Task<IReadOnlyList<string>> ReplayAsync(HttpClient client, string query = "", string? lastEventId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/events" + query);
        if (lastEventId is not null)
            request.Headers.Add("Last-Event-ID", lastEventId);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        var received = new List<string>();
        while (await reader.ReadLineAsync(Ct) is { } line && line != ": ping")
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                received.Add(line);
        return received;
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

    /// <summary>兩個對話各一則訊息與事件，之後 <see cref="Mine"/> 再有一個事件（同一個 fixture 只加一次）。</summary>
    private async Task AddEventsAsync()
    {
        await using var db = await _fx.Services.GetRequiredService<IDbContextFactory<GatewayDbContext>>().CreateDbContextAsync(Ct);
        if (await db.Conversations.AnyAsync(c => c.Id == Other, Ct))
            return;
        foreach (var (chat, id) in new[] { (Mine, MineMessage), (Other, OtherMessage) })
        {
            db.Conversations.Add(new Conversation { Id = chat, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
            db.MessageEvents.Add(new MessageEvent
            {
                Id = id, ConversationId = chat, SenderMri = "8:bob", SenderName = "Bob", MessageType = "Text", Content = "scoped", SearchText = "scoped",
                ComposeTime = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, RawJson = "{}",
            });
            db.PublishedEvents.Add(new PublishedEvent { MessageId = id, ConversationId = chat, Payload = $$"""{"conversationId":"{{chat}}"}""", PublishedAt = DateTimeOffset.UtcNow });
        }
        await db.SaveChangesAsync(Ct);
        db.PublishedEvents.Add(new PublishedEvent { MessageId = MineMessage, ConversationId = Mine, Payload = $$"""{"conversationId":"{{Mine}}"}""", PublishedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
    }
}
