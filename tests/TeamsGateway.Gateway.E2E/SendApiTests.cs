using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Threading.Channels;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.E2E;

/// <summary>
/// Runs the send API's optional fields once against real Teams (ADR 0012): <c>html</c>, a custom <c>clientMessageId</c>, a <c>replyToId</c> quoted reply,
/// and the <c>messageId</c> Teams gives in the response. These formats are all reverse engineered, so a change in Teams blows up here.
/// Each run sends two messages to the self-test group: the first is HTML, the second quotes it.
/// </summary>
public sealed class SendApiTests(GatewayFixture fx) : IClassFixture<GatewayFixture>
{
    // What comes back isn't necessarily pushed by Trouter (polling picks it up too). Push isn't checked here, so wait longer
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The first is HTML with a 16-digit clientMessageId in the format of a Slack ts: the response's messageId is the id of the message that is pushed back,
    /// which has the same clientMessageId, type RichText/Html, and its formatting tags.
    /// The second quotes the first through replyToId: its content starts with a Reply blockquote, and Teams marks qtdMsgs as Valid (it counts as a real reply, not just a quote that displays).
    /// </summary>
    [LiveFact]
    public async Task Html_send_and_quote_reply_round_trip()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = Guid.NewGuid().ToString("N");
        var clientMessageId = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}{Random.Shared.Next(1_000_000):D6}");

        // The gateway has fixed the cursor by the time the header arrives, so any later event is sure to be delivered
        using var events = await fx.Client.GetAsync(
            $"/v1/events?chats={Uri.EscapeDataString(fx.Chat)}", HttpCompletionOption.ResponseHeadersRead, ct);
        events.EnsureSuccessStatusCode();
        var pushed = Channel.CreateUnbounded<Pushed>();
        _ = ReadEventsAsync(await events.Content.ReadAsStreamAsync(ct), pushed.Writer, ct);

        var first = await SendAsync(new SendMessageRequest(Html: $"<p>e2e html <b>{marker}</b></p>", ClientMessageId: clientMessageId), ct);
        Assert.Equal(clientMessageId, first.ClientMessageId);
        Assert.Matches("^[0-9]+$", first.MessageId ?? "");

        var firstPushed = await WaitForAsync(pushed.Reader, first.MessageId!, ct);
        Assert.Equal(clientMessageId, firstPushed.Message.ClientMessageId);
        Assert.Equal("RichText/Html", firstPushed.Message.Type);
        Assert.Contains($"<b>{marker}</b>", firstPushed.Message.Content);

        // The first can only be quoted once it has reached the gateway (was pushed back): replyToId only takes messages the gateway has received
        var second = await SendAsync(new SendMessageRequest(Text: $"e2e reply {marker}", ReplyToId: first.MessageId), ct);
        var secondPushed = await WaitForAsync(pushed.Reader, second.MessageId!, ct);
        Assert.Equal("RichText/Html", secondPushed.Message.Type);
        Assert.Contains("http://schema.skype.com/Reply", secondPushed.Message.Content);
        Assert.Contains($"itemid=\"{first.MessageId}\"", secondPushed.Message.Content);
        Assert.Contains($"e2e reply {marker}", secondPushed.Message.Content);
        var quoted = Assert.Single(QuotedMessages(secondPushed.Raw));
        Assert.Equal(first.MessageId, quoted.GetProperty("messageId").ToString());
        Assert.Equal("Valid", quoted.GetProperty("validationResult").GetString());

        // Reading it back (chatsvc's read path) gives the clientMessageId too
        var page = await fx.Client.GetFromJsonAsync<MessagePage>($"/v1/chats/{fx.Chat}/messages?limit=20", ct);
        Assert.Contains(page!.Messages, m => m.Id == first.MessageId && m.ClientMessageId == clientMessageId);
    }

    /// <summary>
    /// Edit and delete our own messages (ADR 0013): PUT replaces the whole message; what is pushed back is an edit with the same id and the same clientMessageId (the sender recognizes its own by it).
    /// An edit of a quoted reply passes replyToId again, and the quote stays and is still Valid. DELETE is pushed back as a deletion; editing a deleted message gives 409, one that doesn't exist 404.
    /// Each run sends two more messages to the self-test group and deletes them at the end.
    /// </summary>
    [LiveFact, MinGatewayVersion("0.7.0")]
    public async Task Edit_and_delete_round_trip()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = Guid.NewGuid().ToString("N");
        var clientMessageId = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}{Random.Shared.Next(1_000_000):D6}");

        using var events = await fx.Client.GetAsync(
            $"/v1/events?chats={Uri.EscapeDataString(fx.Chat)}", HttpCompletionOption.ResponseHeadersRead, ct);
        events.EnsureSuccessStatusCode();
        var pushed = Channel.CreateUnbounded<Pushed>();
        _ = ReadEventsAsync(await events.Content.ReadAsStreamAsync(ct), pushed.Writer, ct);

        var first = await SendAsync(new SendMessageRequest(Text: $"e2e edit {marker}", ClientMessageId: clientMessageId), ct);
        await WaitForAsync(pushed.Reader, first.MessageId!, ct);
        await ChangeAsync(HttpMethod.Put, first.MessageId!, new EditMessageRequest(Html: $"<p>e2e edited <b>{marker}</b></p>"), ct);
        var edited = await WaitForAsync(pushed.Reader, first.MessageId!, ct, m => m.Edited);
        Assert.Contains($"<b>{marker}</b>", edited.Message.Content);
        Assert.Equal(clientMessageId, edited.Message.ClientMessageId);

        // The quoted message has to reach the gateway before it can be quoted
        var reply = await SendAsync(new SendMessageRequest(Text: $"e2e reply {marker}", ReplyToId: first.MessageId), ct);
        await WaitForAsync(pushed.Reader, reply.MessageId!, ct);
        await ChangeAsync(HttpMethod.Put, reply.MessageId!, new EditMessageRequest(Text: $"e2e reply edited {marker}", ReplyToId: first.MessageId), ct);
        var replyEdited = await WaitForAsync(pushed.Reader, reply.MessageId!, ct, m => m.Edited);
        Assert.Contains($"e2e reply edited {marker}", replyEdited.Message.Content);
        Assert.Contains("http://schema.skype.com/Reply", replyEdited.Message.Content);
        Assert.Equal("Valid", Assert.Single(QuotedMessages(replyEdited.Raw)).GetProperty("validationResult").GetString());

        foreach (var id in new[] { reply.MessageId!, first.MessageId! })
        {
            await ChangeAsync(HttpMethod.Delete, id, null, ct);
            await WaitForAsync(pushed.Reader, id, ct, m => m.Deleted);
        }

        using var editDeleted = await fx.Client.PutAsJsonAsync(MessageUrl(first.MessageId!), new EditMessageRequest(Text: "too late"), ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, editDeleted.StatusCode);
        using var deleteMissing = await fx.Client.DeleteAsync(MessageUrl("1"), ct);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, deleteMissing.StatusCode);
    }

    private string MessageUrl(string messageId) => $"/v1/chats/{Uri.EscapeDataString(fx.Chat)}/messages/{messageId}";

    private async Task ChangeAsync(HttpMethod method, string messageId, EditMessageRequest? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, MessageUrl(messageId)) { Content = body is null ? null : JsonContent.Create(body) };
        using var resp = await fx.Client.SendAsync(request, ct);
        if (!resp.IsSuccessStatusCode)
            Assert.Fail($"{method} {messageId} failed with HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
    }

    private async Task<SendMessageResult> SendAsync(SendMessageRequest request, CancellationToken ct)
    {
        using var resp = await fx.Client.PostAsJsonAsync($"/v1/chats/{fx.Chat}/messages", request, ct);
        if (!resp.IsSuccessStatusCode)
            Assert.Fail($"Send failed with HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
        return (await resp.Content.ReadFromJsonAsync<SendMessageResult>(ct))!;
    }

    /// <summary>Waits until that message is pushed back; without <paramref name="match"/>, the time it was new (not an edit).</summary>
    private static async Task<Pushed> WaitForAsync(ChannelReader<Pushed> reader, string messageId, CancellationToken ct, Func<MessageDto, bool>? match = null)
    {
        match ??= m => !m.Edited;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PushTimeout);
        try
        {
            await foreach (var item in reader.ReadAllAsync(timeout.Token))
                if (item.Message.Id == messageId && match(item.Message))
                    return item;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Falls through to Fail below
        }
        Assert.Fail($"Message {messageId} did not come back over SSE within {PushTimeout.TotalSeconds}s");
        throw new UnreachableException();
    }

    private static async Task ReadEventsAsync(Stream stream, ChannelWriter<Pushed> writer, CancellationToken ct)
    {
        try
        {
            await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
            {
                if (item.EventType != EventKinds.Message)
                    continue;
                using var doc = JsonDocument.Parse(item.Data);
                var message = doc.RootElement.Deserialize<MessageDto>(JsonSerializerOptions.Web)!;
                var raw = doc.RootElement.TryGetProperty("raw", out var r) ? r.Clone() : default;
                await writer.WriteAsync(new Pushed(message, raw), ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The test is over and the connection is closed
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary><c>properties.qtdMsgs</c>: a stringified JSON array in a push, an array when read back; takes both.</summary>
    private static IReadOnlyList<JsonElement> QuotedMessages(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("properties", out var props) || !props.TryGetProperty("qtdMsgs", out var qtd))
            return [];
        using var doc = qtd.ValueKind == JsonValueKind.String ? JsonDocument.Parse(qtd.GetString()!) : null;
        var array = doc?.RootElement ?? qtd;
        return array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Select(e => e.Clone()).ToList() : [];
    }

    private readonly record struct Pushed(MessageDto Message, JsonElement Raw);
}
