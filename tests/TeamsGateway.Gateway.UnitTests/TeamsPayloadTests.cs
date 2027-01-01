using System.Net.Http.Json;
using System.Text.Json;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>
/// The bodies sent to Teams went from anonymous objects to named records + source-gen: the JSON on the wire has to match character for character (the protocol is reverse engineered, and any difference may break it).
/// Each previous is a copy of the original code with its original serialization.
/// </summary>
public class TeamsPayloadTests
{
    private const string Token = "skype-token";
    private const string Epid = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string Surl = "https://pub-ent-sece-12-t.trouter.skype.com/v4/f/abc/";

    [Fact]
    public void Client_info()
    {
        var previous = JsonSerializer.Serialize(new { cv = "2026.39.01.1", ua = "TeamsCDL", hr = "", v = TeamsAuthConstants.ClientVersion });
        Assert.Equal(previous, TrouterClient.ClientInfo);
    }

    [Fact]
    public void Authenticate_frame()
    {
        var previous = JsonSerializer.Serialize(new
        {
            name = "user.authenticate",
            args = new object[] { new { headers = new Dictionary<string, string> { ["X-Skypetoken"] = Token } } },
        });
        Assert.Equal(previous, TrouterClient.AuthenticateJson(Token));
    }

    [Fact]
    public void Message_loss_ack_echoes_args()
    {
        using var doc = JsonDocument.Parse("""{"name":"trouter.message_loss","args":[{"droppedIndicators":[{"tag":"x","etag":"1"}]}]}""");
        var args = doc.RootElement.GetProperty("args");

        var previous = JsonSerializer.Serialize(new { name = "trouter.processed_message_loss", args });
        Assert.Equal(previous, TrouterClient.MessageLossAckJson(args));
    }

    [Fact]
    public void Push_ack()
    {
        var previous = JsonSerializer.Serialize(new
        {
            id = 42L,
            status = 200,
            headers = new Dictionary<string, string> { ["trouter-request"] = "req-1", ["trouter-client"] = "{\"cd\":1}" },
            body = "",
        });
        Assert.Equal(previous, TrouterClient.PushAckJson(42, "req-1"));
    }

    [Fact]
    public async Task Registration_bodies_match_previous_output()
    {
        var ct = TestContext.Current.CancellationToken;

        var main = await PreviousRegistrationAsync(new
        {
            appId = "TeamsCDLWebWorker", aesKey = "", languageId = "en-US", platform = "chrome",
            templateKey = "TeamsCDLWebWorker_2.7", platformUIVersion = TeamsAuthConstants.ClientVersion, productContext = "TFL",
        }, Epid, Surl, ct);
        var goldenGate = await PreviousRegistrationAsync(new
        {
            appId = "TeamsCDLWebWorker", aesKey = "", languageId = "", platform = "chrome",
            templateKey = "TeamsCDLWebWorker_2.3", platformUIVersion = TeamsAuthConstants.ClientVersion, productContext = "",
        }, $"{Epid}_GG", Surl.TrimEnd('/'), ct);

        Assert.Equal(main, await JsonContent.Create(TrouterClient.MainRegistration(Epid, Surl), TeamsJsonContext.Default.RegistrationRequest).ReadAsStringAsync(ct));
        Assert.Equal(goldenGate, await JsonContent.Create(TrouterClient.GoldenGateRegistration(Epid, Surl), TeamsJsonContext.Default.RegistrationRequest).ReadAsStringAsync(ct));
        Assert.Contains("\"trouter\":[", main); // written as TROUTER originally, but JsonContent's Web camelCase sends it in lower case
    }

    [Fact]
    public async Task Chatsvc_send_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var previous = await JsonContent.Create(new
        {
            content = "hi <b>",
            messagetype = "Text",
            contenttype = "text",
            clientmessageid = "1234567890123456789",
            imdisplayname = "teams-gateway",
        }).ReadAsStringAsync(ct);

        var current = await JsonContent.Create(ChatsvcClient.SendBody(new OutgoingMessage("hi <b>"), "1234567890123456789", "teams-gateway"), TeamsJsonContext.Default.ChatsvcSendRequest)
            .ReadAsStringAsync(ct);

        Assert.Equal(previous, current);
    }

    [Fact]
    public async Task Chatsvc_send_body_for_html()
    {
        // HTML is sent as RichText/Html, with the other fields unchanged; without a quote there are no properties
        var ct = TestContext.Current.CancellationToken;
        var body = await JsonContent.Create(ChatsvcClient.SendBody(new OutgoingMessage("<p><b>hi</b></p>", Html: true, ClientMessageId: "1729834567123456"), "1729834567123456", "teams-gateway"),
            TeamsJsonContext.Default.ChatsvcSendRequest).ReadAsStringAsync(ct);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal("<p><b>hi</b></p>", json.GetProperty("content").GetString());
        Assert.Equal("RichText/Html", json.GetProperty("messagetype").GetString());
        Assert.Equal("1729834567123456", json.GetProperty("clientmessageid").GetString());
        Assert.False(json.TryGetProperty("properties", out _));
    }

    [Fact]
    public async Task Chatsvc_edit_body_leaves_out_the_client_message_id()
    {
        // An edit leaves clientmessageid out: the server then keeps the original, by which the sender (the relay) recognizes its own message
        var ct = TestContext.Current.CancellationToken;
        var body = await JsonContent.Create(ChatsvcClient.SendBody(new OutgoingMessage("<p>fixed</p>", Html: true), null, "teams-gateway"),
            TeamsJsonContext.Default.ChatsvcSendRequest).ReadAsStringAsync(ct);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal("<p>fixed</p>", json.GetProperty("content").GetString());
        Assert.False(json.TryGetProperty("clientmessageid", out _));
    }

    // chatsvc hides the error's details in a JSON string inside the message field (text as seen in the spike); null when it can't be read
    [Theory]
    [InlineData("""{"errorCode":209,"message":"{\"subCode\":\"MessageAlreadyDeleted\",\"details\":\"Deleted message cannot be edited.\",\"errorCode\":null,\"errorSubCode\":null}"}""", "MessageAlreadyDeleted")]
    [InlineData("""{"errorCode":404,"message":"{\"subCode\":\"MessageNotFound\",\"details\":\"Message: 1 not found in coldstore\"}"}""", "MessageNotFound")]
    [InlineData("""{"errorCode":400,"message":"Bad request"}""", null)]
    [InlineData("<html>gateway timeout</html>", null)]
    [InlineData("", null)]
    public void Chatsvc_error_sub_code_is_read_from_the_nested_message(string body, string? expected) =>
        Assert.Equal(expected, ChatsvcException.SubCodeOf(body));

    [Fact]
    public void Chatsvc_send_body_for_quote_reply()
    {
        // Quoted reply: a Reply blockquote before the content, and properties.qtdMsgs as a stringified array (the spike showed both are needed); plain text becomes escaped paragraphs
        var quote = new QuotedMessage("1793220565129", "8:live:alice", "Alice <A>", "earlier & older");

        var body = ChatsvcClient.SendBody(new OutgoingMessage("sure <ok>\nsee you"), "1729834567123456", "teams-gateway");
        var reply = ChatsvcClient.SendBody(new OutgoingMessage("sure <ok>\nsee you", Quote: quote), "1729834567123456", "teams-gateway");

        Assert.Equal("Text", body.MessageType);
        Assert.Equal("RichText/Html", reply.MessageType);
        Assert.Equal(
            """<blockquote itemscope="" itemtype="http://schema.skype.com/Reply" itemid="1793220565129">"""
            + """<strong itemprop="mri" itemid="8:live:alice">Alice &lt;A&gt;</strong><span itemprop="time" itemid="1793220565129"></span>"""
            + """<p itemprop="preview">earlier &amp; older</p></blockquote><p>sure &lt;ok&gt;<br>see you</p>""",
            reply.Content);
        Assert.Equal("""[{"messageId":"1793220565129","sender":"8:live:alice","time":1793220565129}]""", reply.Properties!.QtdMsgs);
    }

    [Fact]
    public void Login_cookies_round_trip_in_stored_format()
    {
        List<LoginCookie> cookies = [new("ESTSAUTHPERSISTENT", "v1", ".login.microsoftonline.com", "/"), new("MSPAuth", "v2", "login.live.com", null)];

        var previous = JsonSerializer.Serialize(cookies, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var current = JsonSerializer.Serialize(cookies, TeamsJsonContext.Default.ListLoginCookie);

        Assert.Equal(previous, current); // stored encrypted cookies have this format, and have to stay readable
        Assert.Equal(cookies, JsonSerializer.Deserialize(previous, TeamsJsonContext.Default.ListLoginCookie));
    }

    // The original body of PostRegistrationAsync, copied
    private static Task<string> PreviousRegistrationAsync(object clientDescription, string registrationId, string path, CancellationToken ct)
    {
        var body = new
        {
            clientDescription,
            registrationId,
            nodeId = "",
            transports = new { TROUTER = new[] { new { context = "", path, ttl = 3600 } } },
        };
        return JsonContent.Create(body).ReadAsStringAsync(ct);
    }
}
