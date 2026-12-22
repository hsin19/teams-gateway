using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class TrouterReceiveTests
{
    [Fact]
    public async Task Multibyte_character_split_across_fragments_survives()
    {
        // 「中」是 3 bytes：在它中間切段，各段各自解碼會變成 U+FFFD
        const string text = """3:::{"body":"{\"content\":\"中文訊息\"}"}""";
        var bytes = Encoding.UTF8.GetBytes(text);
        var split = Encoding.UTF8.GetByteCount(text[..text.IndexOf('中')]) + 1;
        var ws = FakeWebSocket.WithFragments([bytes[..split], bytes[split..]]);

        var received = await TrouterClient.ReceiveTextAsync(ws, new byte[64], new ArrayBufferWriter<byte>(), TestContext.Current.CancellationToken);

        Assert.Equal(text, received);
    }

    [Fact]
    public async Task Close_returns_null()
    {
        var ws = FakeWebSocket.WithMessages();
        Assert.Null(await TrouterClient.ReceiveTextAsync(ws, new byte[64], new ArrayBufferWriter<byte>(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Bad_frames_and_failing_handlers_do_not_drop_the_connection()
    {
        // 壞掉的 5: frame、處理會丟例外的推播，都要略過（推播照樣 ack），後面的推播照收
        using var db = new TestDb();
        var trouter = new TrouterClient(
            new SkypeTokenProvider(new SecureStore(db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance),
            new NoHttp(),
            NullLogger<TrouterClient>.Instance);
        var ws = FakeWebSocket.WithMessages(
            "5:1::not json",
            Push(1, "boom"),
            Push(2, "ok"));
        var handled = new List<string?>();

        await trouter.ReceiveLoopAsync(ws, "token", "epid", (incoming, _) =>
        {
            if (incoming.Message.Content == "boom")
                throw new InvalidOperationException("The database is briefly unwritable");
            handled.Add(incoming.Message.Content);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(["ok"], handled);
        Assert.Equal(2, ws.Sent.Count(s => s.StartsWith("3:::", StringComparison.Ordinal))); // 兩則推播都有 ack
    }

    // 只有第一筆註冊時收得到的只有自己帳號發的訊息，別人的不會推來
    [Fact]
    public async Task Connecting_registers_for_both_kinds_of_pushes()
    {
        using var db = new TestDb();
        var registrar = new Registrar();
        var trouter = new TrouterClient(
            new SkypeTokenProvider(new SecureStore(db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance),
            registrar,
            NullLogger<TrouterClient>.Instance);
        var ws = FakeWebSocket.WithMessages("""5:1::{"name":"trouter.connected","args":[{"surl":"https://trouter.test/v4/f/x/"}]}""");

        await trouter.ReceiveLoopAsync(ws, "token", "epid", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(["epid", "epid_GG"], registrar.Ids);
    }

    // 第二筆沒註冊成功就收不到別人的訊息：不能因為第一筆 200 就當成功，不然不會重連、也沒有 log
    [Fact]
    public async Task Registration_fails_when_either_one_is_refused()
    {
        using var db = new TestDb();
        var registrar = new Registrar { Refused = "epid_GG" };
        var trouter = new TrouterClient(
            new SkypeTokenProvider(new SecureStore(db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance), registrar, NullLogger<TrouterClient>.Instance);

        Assert.Equal(403, await trouter.RegisterAsync("token", "epid", "https://trouter.test/", TestContext.Current.CancellationToken));
    }

    // 編輯 / 刪除走別的 resourceType，不收的話要等到慢更新才補得到
    [Theory]
    [InlineData("NewMessage")]
    [InlineData("MessageUpdate")]
    [InlineData("EditMessage")]
    public async Task New_messages_and_edits_are_both_received(string resourceType)
    {
        using var db = new TestDb();
        var trouter = new TrouterClient(
            new SkypeTokenProvider(new SecureStore(db, new EphemeralDataProtectionProvider()), NullLogger<SkypeTokenProvider>.Instance), new NoHttp(), NullLogger<TrouterClient>.Instance);
        var handled = new List<string?>();

        await trouter.ReceiveLoopAsync(FakeWebSocket.WithMessages(Push(1, "hi", resourceType)), "token", "epid", (incoming, _) =>
        {
            handled.Add(incoming.Message.Content);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(["hi"], handled);
    }

    private static string Push(long id, string content, string resourceType = "NewMessage")
    {
        var body = JsonSerializer.Serialize(new
        {
            resourceType,
            resource = new { id = $"17926400000{id:00}", to = "19:x@thread.v2", messagetype = "Text", content },
        });
        return "3:::" + JsonSerializer.Serialize(new { id, headers = new Dictionary<string, string> { ["trouter-request"] = $"r{id}" }, body });
    }

    /// <summary>記下每筆推播註冊的 registrationId，除了 <see cref="Refused"/> 都回 200。</summary>
    private sealed class Registrar : HttpMessageHandler, IHttpClientFactory
    {
        public List<string?> Ids { get; } = [];

        public string? Refused { get; init; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Ids.Add(body.RootElement.GetProperty("registrationId").GetString());
            return new HttpResponseMessage(Ids[^1] == Refused ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }
}
