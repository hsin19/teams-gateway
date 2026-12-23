using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Mcp;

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

    private static Task<ContentBlock> FakeText(AttachmentDto file) =>
        Task.FromResult<ContentBlock>(new TextContentBlock { Text = $"text of {file.Name}" });

    // 圖片（內嵌 + 圖片附件）照順序抓，接著是文字檔；其他檔案不下載，在說明裡列名字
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

    // 沒有圖片也沒有文字檔：整個回錯誤，agent 才知道拿不到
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
    }
}
