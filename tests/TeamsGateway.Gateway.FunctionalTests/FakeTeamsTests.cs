using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>chatsvc 換成假的：測端點怎麼處理 Teams 的回應。</summary>
public sealed class FakeTeamsFixture : GatewayAppFixture
{
    /// <summary>依請求決定 chatsvc 的回應；沒設就 500。</summary>
    public Func<HttpRequestMessage, (HttpStatusCode Status, string Body)>? Respond { get; set; }

    protected override void ConfigureGateway(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
    {
        services.AddSingleton(sp => new SkypeTokenProvider(sp.GetRequiredService<SecureStore>(), NullLogger<SkypeTokenProvider>.Instance)
        {
            Current = new SkypeToken("token", "live:me", DateTimeOffset.UtcNow.AddHours(8)),
        });
        services.AddHttpClient<ChatsvcClient>().ConfigurePrimaryHttpMessageHandler(() => new Handler(this));
    });

    private sealed class Handler(FakeTeamsFixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = fixture.Respond?.Invoke(request) ?? (HttpStatusCode.InternalServerError, "");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}

public sealed class FakeTeamsTests(FakeTeamsFixture fx) : IClassFixture<FakeTeamsFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 引用會把原文帶過去：拿別的對話的訊息 id 來引用，內容就漏到這個對話了
    [Fact]
    public async Task Message_from_another_chat_cannot_be_quoted()
    {
        const string source = "19:quote-source@thread.v2";
        await AddConversationAsync(source, subscribed: true, syncedThrough: null, message: "1792640000001");
        fx.Respond = _ => (HttpStatusCode.Created, "{}");
        var client = await fx.CreateApiClientAsync(Ct);

        var other = await client.PostAsJsonAsync(Messages("19:quote-other@thread.v2"), new SendMessageRequest("hi", null, null, "1792640000001"), Ct);
        var same = await client.PostAsJsonAsync(Messages(source), new SendMessageRequest("hi", null, null, "1792640000001"), Ct);

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.OK), (other.StatusCode, same.StatusCode));
    }

    // 在 Teams 上已經刪掉的：回 409 讓呼叫端知道重試也沒用
    [Fact]
    public async Task Editing_a_deleted_message_is_a_conflict()
    {
        fx.Respond = _ => (HttpStatusCode.Forbidden, """{"message":"{\"subCode\":\"MessageAlreadyDeleted\"}"}""");
        var client = await fx.CreateApiClientAsync(Ct);

        var response = await client.PutAsJsonAsync(Messages("19:x@thread.v2") + "/1792640000000", new EditMessageRequest("hi", null, null), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    // 重新訂閱：沒追的那段不是漏接。水位線留著的話，這次回補失敗後輪詢會從那裡補，把整段舊訊息發給訂閱者
    [Fact]
    public async Task Resubscribing_forgets_the_old_watermark()
    {
        const string chat = "19:resubscribed@thread.v2";
        await AddConversationAsync(chat, subscribed: false, syncedThrough: DateTimeOffset.UtcNow.AddDays(-2));
        fx.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
            ? (HttpStatusCode.Forbidden, "")
            : (HttpStatusCode.OK, """{"conversations":[]}""");

        try
        {
            await fx.CreateAdminClient().PutAsJsonAsync("/admin/subscriptions", new { chat }, Ct);
        }
        catch (Exception ex) when (ex is ChatsvcException)
        {
            // 回補失敗，TestServer 會把沒處理的例外直接丟出來
        }

        await using var db = await Factory.CreateDbContextAsync(Ct);
        var conversation = await db.Conversations.SingleAsync(c => c.Id == chat, Ct);
        Assert.True(conversation.Subscribed);
        Assert.Null(conversation.SyncedThrough);
    }

    private IDbContextFactory<GatewayDbContext> Factory => fx.Services.GetRequiredService<IDbContextFactory<GatewayDbContext>>();

    private static string Messages(string chat) => $"/v1/chats/{Uri.EscapeDataString(chat)}/messages";

    private async Task AddConversationAsync(string id, bool subscribed, DateTimeOffset? syncedThrough, string? message = null)
    {
        await using var db = await Factory.CreateDbContextAsync(Ct);
        db.Conversations.Add(new Conversation { Id = id, Subscribed = subscribed, SyncedThrough = syncedThrough, UpdatedAt = DateTimeOffset.UtcNow });
        if (message is not null)
            db.MessageEvents.Add(new MessageEvent
            {
                Id = message, ConversationId = id, SenderMri = "8:bob", SenderName = "Bob", MessageType = "Text", Content = "secret",
                ComposeTime = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, RawJson = "{}",
            });
        await db.SaveChangesAsync(Ct);
    }
}
