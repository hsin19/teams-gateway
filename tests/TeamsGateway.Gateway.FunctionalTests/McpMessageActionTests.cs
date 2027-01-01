using System.Net;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>Quoted replies, edits and deletions over MCP: what is really sent to chatsvc, and that only messages of the linked account (<c>8:live:me</c>) may be touched.</summary>
public sealed class McpMessageActionTests : IClassFixture<FakeTeamsFixture>
{
    private const string Chat = "19:actions@thread.v2";
    private const string Own = "1792640000001";
    private const string Theirs = "1792640000002";
    private const string OwnReply = "1792640000003";
    private const string OwnDeleted = "1792640000004";

    private readonly FakeTeamsFixture _fx;
    private readonly List<(string Method, string Path, JsonElement Body)> _writes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public McpMessageActionTests(FakeTeamsFixture fx)
    {
        _fx = fx;
        fx.Respond = request =>
        {
            if (request.Method == HttpMethod.Get)
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    messages = new object[]
                    {
                        Message(OwnDeleted, "8:live:me", "", new { deletetime = 1792640000009 }),
                        Message(OwnReply, "8:live:me", $"""
                            <blockquote itemscope="" itemtype="http://schema.skype.com/Reply" itemid="{Theirs}"><strong itemprop="mri" itemid="8:live:bob">Bob</strong><span itemprop="time" itemid="{Theirs}"></span><p itemprop="preview">lunch?</p></blockquote><p>okk</p>
                            """),
                        Message(Theirs, "8:live:bob", "<p>lunch?</p>"),
                        Message(Own, "8:live:me", "<p>hello</p>"),
                    },
                }));
            var body = request.Content is null ? default : JsonDocument.Parse(request.Content.ReadAsStringAsync(Ct).GetAwaiter().GetResult()).RootElement.Clone();
            _writes.Add((request.Method.Method, Uri.UnescapeDataString(request.RequestUri!.AbsolutePath), body));
            return (HttpStatusCode.OK, """{"OriginalArrivalTime":1792640000099}""");
        };
    }

    [Fact]
    public async Task Sending_with_reply_to_quotes_that_message()
    {
        var result = await CallAsync("send_message", new() { ["chat"] = Chat, ["text"] = "yes & soon", ["reply_to"] = $"#{Theirs}" });

        Assert.False(result.IsError ?? false, Text(result));
        var (_, _, body) = Assert.Single(_writes);
        var content = body.GetProperty("content").GetString();
        Assert.Contains($"itemid=\"{Theirs}\"", content);
        Assert.Contains("lunch?", content);
        Assert.EndsWith("<p>yes &amp; soon</p>", content);
        Assert.Contains("8:live:bob", body.GetProperty("properties").GetProperty("qtdMsgs").GetString());
    }

    [Fact]
    public async Task Editing_replaces_the_text()
    {
        var result = await CallAsync("edit_message", new() { ["chat"] = Chat, ["message"] = Own, ["text"] = "hello!" });

        Assert.False(result.IsError ?? false, Text(result));
        var (method, path, body) = Assert.Single(_writes);
        Assert.Equal("PUT", method);
        Assert.EndsWith($"/{Chat}/messages/{Own}", path);
        Assert.Equal("hello!", body.GetProperty("content").GetString());
    }

    // An edit in Teams doesn't keep the original quote: without passing it again the message turns into an ordinary one, and the agent wouldn't know
    [Fact]
    public async Task Editing_a_reply_keeps_its_quote()
    {
        await CallAsync("edit_message", new() { ["chat"] = Chat, ["message"] = OwnReply, ["text"] = "ok" });

        var body = Assert.Single(_writes).Body;
        Assert.Contains("lunch?", body.GetProperty("content").GetString());
        Assert.Contains(Theirs, body.GetProperty("properties").GetProperty("qtdMsgs").GetString());
    }

    [Fact]
    public async Task Deleting_removes_the_message()
    {
        var result = await CallAsync("delete_message", new() { ["chat"] = Chat, ["message"] = Own });

        Assert.False(result.IsError ?? false, Text(result));
        var (method, path, _) = Assert.Single(_writes);
        Assert.Equal("DELETE", method);
        Assert.EndsWith($"/messages/{Own}", path);
    }

    [Theory]
    [InlineData("edit_message", Theirs, "sent by Bob")]
    [InlineData("delete_message", Theirs, "sent by Bob")]
    [InlineData("edit_message", OwnDeleted, "was deleted")]
    [InlineData("delete_message", "1792640000050", "No message")]
    public async Task Refuses_what_the_account_cannot_change(string tool, string message, string reason)
    {
        var arguments = new Dictionary<string, object?> { ["chat"] = Chat, ["message"] = message };
        if (tool == "edit_message")
            arguments["text"] = "x";

        var result = await CallAsync(tool, arguments);

        Assert.True(result.IsError);
        Assert.Contains(reason, Text(result));
        Assert.Empty(_writes);
    }

    // Ids are normally left out (to save tokens) and only asked for when replying or editing
    [Fact]
    public async Task Reading_shows_ids_only_when_asked()
    {
        var plain = Text(await CallAsync("read_messages", new() { ["chat"] = Chat }));
        var withIds = Text(await CallAsync("read_messages", new() { ["chat"] = Chat, ["ids"] = true }));

        Assert.DoesNotContain($"#{Theirs}", plain);
        Assert.Contains($"Bob #{Theirs}: lunch?", withIds);
    }

    private static object Message(string id, string from, string content, object? properties = null) => new
    {
        id, from = $"https://chatsvc.test/v1/users/ME/contacts/{from}", imdisplayname = from == "8:live:bob" ? "Bob" : "teams-gateway",
        messagetype = "RichText/Html", content, composetime = "2026-10-22T09:33:20Z", version = id, properties = properties ?? new { },
    };

    private async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> arguments)
    {
        var (_, apiKey) = await _fx.CreateApiKeyAsync(Ct);
        var http = _fx.CreateClient();
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {apiKey}" },
        }, http, ownsHttpClient: true), cancellationToken: Ct);
        return await mcp.CallToolAsync(tool, arguments, cancellationToken: Ct);
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
