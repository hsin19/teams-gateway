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

/// <summary>With a fake chatsvc: tests how the endpoints handle what Teams answers.</summary>
public sealed class FakeTeamsFixture : GatewayAppFixture
{
    /// <summary>Decides chatsvc's response to a request; 500 when not set.</summary>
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

    // A quote carries the original text along: quoting the message id of another chat would leak its content into this one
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

    // Already deleted in Teams: 409 tells the caller that retrying won't help
    [Fact]
    public async Task Editing_a_deleted_message_is_a_conflict()
    {
        fx.Respond = _ => (HttpStatusCode.Forbidden, """{"message":"{\"subCode\":\"MessageAlreadyDeleted\"}"}""");
        var client = await fx.CreateApiClientAsync(Ct);

        var response = await client.PutAsJsonAsync(Messages("19:x@thread.v2") + "/1792640000000", new EditMessageRequest("hi", null, null), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    // Subscribing again: the stretch without a subscription is not a gap. If the watermark stayed, polling would catch up from there after this backfill fails and send all those old messages to subscribers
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
            // The backfill fails, and TestServer throws the unhandled exception straight at the caller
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
