using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Teams;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>打 chatsvc 的那幾步：token 被拒、翻頁找訊息、發話的 id。</summary>
public sealed class ChatsvcRequestTests : IDisposable
{
    private const string Conv = "19:x@thread.v2";
    private readonly TestDb _db = new();
    private readonly SkypeTokenProvider _tokens;

    public ChatsvcRequestTests() =>
        _tokens = new SkypeTokenProvider(new SecureStore(_db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance)
        {
            Current = Token("old"),
        };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 好幾個請求同時 401：等的期間別人已經換到新的就用它，不能每個都重跑登入（會被限流）。這裡沒有 cookie，真的去重換就會丟例外
    [Fact]
    public async Task Unauthorized_request_reuses_a_token_minted_meanwhile()
    {
        var used = new List<string>();
        var chatsvc = Client(request =>
        {
            used.Add(request.Headers.GetValues("x-skypetoken").Single());
            _tokens.Current = Token("new");
            return used[^1] == "old" ? (HttpStatusCode.Unauthorized, "") : (HttpStatusCode.OK, """{"conversations":[]}""");
        });

        await chatsvc.GetConversationsAsync(Ct);

        Assert.Equal(["old", "new"], used);
    }

    // 訊息 id 是發話時間、翻頁看的是 version，不保證同一個時鐘：差幾秒不能就當成翻過頭
    [Fact]
    public async Task Finding_a_message_allows_for_clock_differences()
    {
        const long id = 1792640000000;
        var chatsvc = Client(request => (HttpStatusCode.OK, request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal)
            ? Page(id)
            : Page(id - 5000, next: "https://teams.test/messages?page=2")));

        Assert.Equal($"{id}", (await chatsvc.FindMessageAsync(Conv, $"{id}", Ct))?.Id);
    }

    // 沒指定 clientMessageId 時不能用時間戳：同一毫秒的兩則會撞號，網頁版畫成一則
    [Fact]
    public async Task Generated_client_message_ids_are_not_timestamps()
    {
        var chatsvc = Client(_ => (HttpStatusCode.Created, "{}"));

        var first = await chatsvc.SendMessageAsync(Conv, "hi", "me", Ct);
        var second = await chatsvc.SendMessageAsync(Conv, "hi", "me", Ct);

        Assert.Equal(19, first.ClientMessageId.Length); // 毫秒時間戳是 13 碼
        Assert.NotEqual(first.ClientMessageId, second.ClientMessageId);
    }

    public void Dispose() => _db.Dispose();

    private static SkypeToken Token(string value) => new(value, "live:me", DateTimeOffset.UtcNow.AddHours(8));

    private static string Page(long id, string? next = null) => JsonSerializer.Serialize(new
    {
        messages = new[] { new { id = $"{id}", messagetype = "Text", content = "hi", version = $"{id}" } },
        _metadata = new { backwardLink = next },
    });

    private ChatsvcClient Client(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) =>
        new(new HttpClient(new Handler(respond)) { BaseAddress = new Uri("https://teams.test/v1/users/ME/") }, _tokens, NullLogger<ChatsvcClient>.Instance);

    private sealed class Handler(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
