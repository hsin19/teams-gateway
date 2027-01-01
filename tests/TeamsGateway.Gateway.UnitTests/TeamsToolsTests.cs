using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Mcp;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public class TeamsToolsTests
{
    private static readonly AttachmentDto GoodMorning = new("good-morning.jpg", "jpg", "https://us-api.asm.skype.com/v1/objects/0-b/views/imgo", "https://1drv.ms/i/c/x/abc");
    private static readonly AttachmentDto Recipe = new("recipe.pdf", "pdf", "", "https://1drv.ms/b/c/x/def");

    private static readonly AttachmentDto Orders = new("orders.CSV", "csv", "", "https://1drv.ms/x/c/x/ghi");

    private static MessageDto Msg(string content, params AttachmentDto[] attachments) =>
        new("1767310200000", "19:abc@thread.v2", "8:live:grandma", "Grandma", "RichText/Html", content, 1, DateTimeOffset.UnixEpoch, 1, Attachments: attachments);

    private static Task<ContentBlock> FakeFetch(string url, int n) =>
        Task.FromResult<ContentBlock>(new TextContentBlock { Text = $"fetched {n}: {url}" });

    private static Task<string> FakeText(AttachmentDto file, int limit) => Task.FromResult($"text of {file.Name}");

    private static AttachmentDto TextFile(int n) => new($"{n}.txt", "txt", "", $"https://1drv.ms/t/c/x/{n}");

    // Images (inline + image attachments) are fetched in order, then text files; other files aren't downloaded, only named in the description
    [Fact]
    public async Task Returns_images_and_text_files_and_names_the_rest()
    {
        var msg = Msg("""<p><img src="https://us-api.asm.skype.com/v1/objects/0-a/views/imgo"></p>""", GoodMorning, Recipe, Orders);

        var result = await TeamsTools.AttachmentsAsync(msg, FakeFetch, FakeText);

        Assert.Equal(
            [
                "2 image(s) and 1 text file(s) in message 1767310200000; files not opened: recipe.pdf",
                "fetched 1: https://us-api.asm.skype.com/v1/objects/0-a/views/imgo",
                "fetched 2: https://us-api.asm.skype.com/v1/objects/0-b/views/imgo",
                "text of orders.CSV",
            ],
            result.Content.OfType<TextContentBlock>().Select(c => c.Text));
    }

    // Neither images nor text files: the whole call is an error, so the agent knows there is nothing to get
    [Fact]
    public async Task Only_other_files_is_an_error()
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => TeamsTools.AttachmentsAsync(Msg("", Recipe), FakeFetch, FakeText));

        Assert.Contains("Only images and text files", ex.Message);
        Assert.Contains("recipe.pdf", ex.Message);
    }

    [Fact]
    public async Task Message_without_attachments_is_an_error() =>
        await Assert.ThrowsAsync<McpException>(() => TeamsTools.AttachmentsAsync(Msg("<p>good morning</p>"), FakeFetch, FakeText));

    [Fact]
    public void Text_files_are_decoded_and_cut_when_long()
    {
        Assert.Equal("a.txt:\n中文", TeamsTools.FileText("a.txt", Encoding.UTF8.GetBytes("中文")));
        Assert.Equal("a.csv:\n中文", TeamsTools.FileText("a.csv", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("中文")]));
        Assert.StartsWith("a.log (first 20000 of 30000 characters):", TeamsTools.FileText("a.log", new byte[30_000].Select(_ => (byte)'x').ToArray()));
        Assert.Contains("not UTF-8", TeamsTools.FileText("a.txt", [0xA4, 0xA4, 0xA4, 0xE5])); // Big5
        Assert.Contains("not UTF-8", TeamsTools.FileText("a.log", [0x41, 0, 1, 2])); // valid UTF-8, but really a binary file
    }

    [Fact]
    public void Long_text_is_not_cut_in_the_middle_of_an_emoji()
    {
        var text = TeamsTools.FileText("a.txt", Encoding.UTF8.GetBytes("abc😀def"), limit: 4);

        Assert.Equal("a.txt (first 3 of 8 characters):\nabc", text);
    }

    // The limit is for the whole call, not for each file; when the first ones are short, more of the later ones is shown
    [Fact]
    public async Task Text_files_share_one_limit()
    {
        var limits = new List<int>();
        var msg = Msg("", TextFile(1), TextFile(2), TextFile(3));

        var result = await TeamsTools.AttachmentsAsync(msg, FakeFetch, (_, limit) =>
        {
            limits.Add(limit);
            return Task.FromResult(new string('x', limits.Count == 1 ? 10 : limit));
        });

        Assert.Equal([TeamsTools.MaxTextChars / 3, (TeamsTools.MaxTextChars - 10) / 2, (TeamsTools.MaxTextChars - 10) / 2], limits);
        Assert.True(result.Content.OfType<TextContentBlock>().Skip(1).Sum(c => c.Text.Length) <= TeamsTools.MaxTextChars);
    }

    [Fact]
    public async Task Text_files_past_the_maximum_are_named()
    {
        var result = await TeamsTools.AttachmentsAsync(Msg("", [.. Enumerable.Range(1, 7).Select(TextFile)]), FakeFetch, FakeText);

        Assert.Equal("0 image(s) and 7 text file(s) in message 1767310200000, showing the first 5 text files; files not opened: 6.txt, 7.txt",
            result.Content.OfType<TextContentBlock>().First().Text);
        Assert.Equal(6, result.Content.Count);
    }

    // A file that can't be fetched only affects itself: images and files already fetched are still returned
    [Fact]
    public async Task A_file_that_cannot_be_fetched_becomes_a_note()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("1.txt: no route", await TeamsTools.FetchTextAsync(Media(new HttpRequestException("no route")), TextFile(1), 100, ct));
        Assert.Equal("1.txt: timed out", await TeamsTools.FetchTextAsync(Media(new TaskCanceledException("timed out")), TextFile(1), 100, ct));
        Assert.Contains("no share link", await TeamsTools.FetchTextAsync(Media(new HttpRequestException()), TextFile(1) with { ShareUrl = null }, 100, ct));
    }

    [Fact]
    public async Task Cancelling_the_call_is_not_reported_as_a_missing_file()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TeamsTools.FetchTextAsync(Media(new TaskCanceledException()), TextFile(1), 100, cancelled.Token));
    }

    // OneDrive share links are fetched anonymously, without a token
    private static MediaClient Media(Exception failure) => new(new HttpClient(new Failing(failure)), null!);

    private sealed class Failing(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw failure;
    }
}
