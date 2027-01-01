using System.Net;
using System.Net.Http.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>Input checks of /v1/chats: refused before chatsvc is called, so Teams isn't touched.</summary>
public sealed class ChatsEndpointTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Theory]
    [InlineData("https://attacker.example/api/chatsvc/consumer/v1/users/ME/conversations/19:abc@thread.v2/messages")]
    [InlineData("https://teams.live.com/api/chatsvc/consumer/v1/users/ME/conversations/19:other@thread.v2/messages")]
    public async Task Foreign_cursor_is_rejected_before_calling_teams(string cursor)
    {
        // The cursor is sent out as is together with the skypetoken: another host or another chat is always 400
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.GetAsync(
            $"/v1/chats/{Uri.EscapeDataString("19:abc@thread.v2")}/messages?cursor={Uri.EscapeDataString(cursor)}", ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Theory]
    [InlineData(null, null, null, null)]                                   // neither text nor html
    [InlineData("hi", "<p>hi</p>", null, null)]                            // both
    [InlineData("hi", null, "abc", null)]                                  // clientMessageId is not a number
    [InlineData("hi", null, "12345678901234567890", null)]                 // more than 19 digits
    [InlineData("hi", null, null, "1792640000000")]                        // quotes a message the gateway never received
    public async Task Invalid_send_is_rejected_before_calling_teams(string? text, string? html, string? clientMessageId, string? replyToId)
    {
        // A sent message can't be taken back: wrong parameters are always 400, without calling Teams
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.PostAsJsonAsync($"/v1/chats/{Uri.EscapeDataString("19:abc@thread.v2")}/messages", new SendMessageRequest(text, html, clientMessageId, replyToId), ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Theory]
    [InlineData(null, null, "1792640000000", null)]                        // neither text nor html
    [InlineData("hi", "<p>hi</p>", "1792640000000", null)]                 // both
    [InlineData("hi", null, "abc", null)]                                  // messageId is not a Teams message id
    [InlineData("hi", null, "1792640000000", "1792640000001")]             // quotes a message the gateway never received
    public async Task Invalid_edit_is_rejected_before_calling_teams(string? text, string? html, string messageId, string? replyToId)
    {
        // An edit replaces the whole message: wrong parameters are always 400, without calling Teams
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.PutAsJsonAsync(
            $"/v1/chats/{Uri.EscapeDataString("19:abc@thread.v2")}/messages/{Uri.EscapeDataString(messageId)}", new EditMessageRequest(text, html, replyToId), ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Delete_with_a_non_teams_message_id_is_rejected_before_calling_teams()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await fx.CreateApiClientAsync(ct);

        var resp = await client.DeleteAsync($"/v1/chats/{Uri.EscapeDataString("19:abc@thread.v2")}/messages/abc", ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }
}
