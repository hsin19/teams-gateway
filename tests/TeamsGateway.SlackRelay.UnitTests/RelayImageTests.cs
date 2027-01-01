using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// Relaying images to Slack: <c>views/imgo</c> in a message is Teams' preview (at most 800px wide, recompressed as JPEG).
/// The relay first fetches the original of the same object, and falls back to the preview only when it can't be fetched or Slack can't display its format. An attached image that is only in OneDrive is fetched through its share link.
/// The contents are made up.
/// </summary>
public class RelayImageTests
{
    private const string Conv = "19:x@thread.v2";
    private const string Preview = "https://us-api.asm.skype.com/v1/objects/0-a/views/imgo";
    private const string Original = "https://us-api.asm.skype.com/v1/objects/0-a/views/imgpsh_fullsize_anim";
    private const string Share = "https://1drv.ms/i/c/x/abc";

    // Inline image: once the original is fetched it is used, and the preview isn't fetched
    [Fact]
    public async Task Inline_image_relays_the_full_size_original()
    {
        var gateway = new MediaGateway { [Original] = (HttpStatusCode.OK, "image/png") };

        var images = await RelayAsync(gateway, $"<p><img src=\"{Preview}\"></p>");

        Assert.Equal([Original], gateway.Fetched);
        Assert.Equal(["F1"], images);
    }

    // An image attachment's preview URL is views/imgo too, and is replaced by the original in the same way
    [Fact]
    public async Task Attached_image_relays_the_full_size_original()
    {
        var gateway = new MediaGateway { [Original] = (HttpStatusCode.OK, "image/png") };

        var images = await RelayAsync(gateway, "<p>look</p>", [new AttachmentDto("photo.png", "png", Preview, "https://1drv.ms/i/c/x/abc")]);

        Assert.Equal([Original], gateway.Fetched);
        Assert.Equal(["F1"], images);
    }

    // The original can't be fetched (the gateway returns 502): fall back to the preview, and the image is still relayed
    [Fact]
    public async Task Falls_back_to_the_preview_when_the_original_fails()
    {
        var gateway = new MediaGateway
        {
            [Original] = (HttpStatusCode.BadGateway, "application/problem+json"),
            [Preview] = (HttpStatusCode.OK, "image/jpeg"),
        };

        var images = await RelayAsync(gateway, $"<p><img src=\"{Preview}\"></p>");

        Assert.Equal([Original, Preview], gateway.Fetched);
        Assert.Equal(["F1"], images);
    }

    // The original has a format Slack's image block can't display (webp): fall back to the preview, which is always JPEG
    [Fact]
    public async Task Falls_back_to_the_preview_when_slack_cannot_show_the_original()
    {
        var gateway = new MediaGateway
        {
            [Original] = (HttpStatusCode.OK, "image/webp"),
            [Preview] = (HttpStatusCode.OK, "image/jpeg"),
        };

        var images = await RelayAsync(gateway, $"<p><img src=\"{Preview}\"></p>");

        Assert.Equal([Original, Preview], gateway.Fetched);
        Assert.Equal(["F1"], images);
    }

    // A URL that isn't views/imgo (already the original, and so on) is fetched as it is
    [Fact]
    public async Task Other_media_urls_are_fetched_as_is()
    {
        var gateway = new MediaGateway { [Original] = (HttpStatusCode.OK, "image/gif") };

        var images = await RelayAsync(gateway, $"<p><img src=\"{Original}\"></p>");

        Assert.Equal([Original], gateway.Fetched);
        Assert.Equal(["F1"], images);
    }

    // An attached image that is only in OneDrive (no preview): fetch the original by its share link through the gateway and post it as an image, no longer as an attachment link
    [Fact]
    public async Task OneDrive_only_image_is_relayed_through_its_share_link()
    {
        var gateway = new MediaGateway { [Share] = (HttpStatusCode.OK, "image/png") };

        var post = await PostAsync(gateway, "", [new AttachmentDto("pasted-image.png", "png", null, Share)]);

        Assert.Equal([Share], gateway.Fetched);
        Assert.Equal(["F1"], Images(post));
        Assert.DoesNotContain("Attachment", post.GetProperty("text").GetString());
    }

    // The OneDrive image can't be fetched (the share isn't public, Slack can't display the format…): fall back to posting the share link, without saying it couldn't be relayed
    [Fact]
    public async Task OneDrive_only_image_falls_back_to_the_link_when_it_cannot_be_fetched()
    {
        var gateway = new MediaGateway(); // always 502

        var post = await PostAsync(gateway, "", [new AttachmentDto("pasted-image.png", "png", null, Share)]);

        Assert.Empty(Images(post));
        var text = post.GetProperty("text").GetString()!;
        Assert.Contains($"Attachment: <{Share}|pasted-image.png>", text);
        Assert.DoesNotContain("could not be forwarded", text);
    }

    // An image with a preview can't be fetched: note that it couldn't be relayed, as before (no link instead)
    [Fact]
    public async Task Previewed_image_that_fails_is_still_noted_as_not_forwarded()
    {
        var post = await PostAsync(new MediaGateway(), "<p>look</p>", [new AttachmentDto("photo.png", "png", Preview, Share)]);

        var text = post.GetProperty("text").GetString()!;
        Assert.Contains("_(1 image could not be forwarded)_", text);
        Assert.DoesNotContain("Attachment", text);
    }

    // At most 10 images per message: say so when there are more, don't drop them silently
    [Fact]
    public async Task Images_over_the_limit_are_reported()
    {
        var gateway = new MediaGateway();
        var attachments = Enumerable.Range(0, 12).Select(i => new AttachmentDto($"{i}.png", "png", $"{Preview}{i}", Share)).ToList();
        foreach (var attachment in attachments)
            gateway[attachment.PreviewUrl!] = (HttpStatusCode.OK, "image/png");

        var post = await PostAsync(gateway, "<p>look</p>", attachments);

        Assert.Contains("_(2 images could not be forwarded)_", post.GetProperty("text").GetString());
    }

    // Slack may not have finished processing an image just uploaded (invalid_blocks): wait and try again, and if it keeps failing send plain text only, rather than lose the whole message
    [Theory]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, false)]
    public async Task Images_slack_is_not_ready_for_do_not_lose_the_message(int refusals, bool withImage)
    {
        var slack = new RecordingSlack
        {
            RespondToBody = (method, body) => method == "chat.postMessage" && body.TryGetProperty("blocks", out _) && refusals-- > 0
                ? """{"ok":false,"error":"invalid_blocks"}""" : null,
        };
        var client = new SlackClient(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance) { FileNotReadyDelays = [TimeSpan.Zero] };

        Assert.NotNull(await client.PostMessageAsync("C1", "hi", teamsId: null, version: null, images: ["F1"], TestContext.Current.CancellationToken));

        var sent = slack.Requests[^1].Body;
        Assert.Equal(withImage, sent.TryGetProperty("blocks", out _));
        Assert.Equal(!withImage, sent.GetProperty("text").GetString()!.Contains("could not be displayed", StringComparison.Ordinal));
    }

    /// <summary>Relays one of Bob's messages and returns the Slack file ids that the image blocks of the Slack message refer to.</summary>
    private static async Task<IReadOnlyList<string>> RelayAsync(MediaGateway gateway, string content, IReadOnlyList<AttachmentDto>? attachments = null) =>
        Images(await PostAsync(gateway, content, attachments));

    private static IReadOnlyList<string> Images(JsonElement post) =>
        post.TryGetProperty("blocks", out var blocks)
            ? blocks.EnumerateArray()
                .Where(b => b.GetProperty("type").GetString() == "image")
                .Select(b => b.GetProperty("slack_file").GetProperty("id").GetString()!)
                .ToList()
            : [];

    /// <summary>Relays one of Bob's messages and returns the <c>chat.postMessage</c> body posted to Slack.</summary>
    private static async Task<JsonElement> PostAsync(MediaGateway gateway, string content, IReadOnlyList<AttachmentDto>? attachments = null)
    {
        var slack = new RecordingSlack();
        slack.Responses["files.getUploadURLExternal"] = """{"ok":true,"upload_url":"https://files.slack.test/upload/F1","file_id":"F1"}""";
        var links = new MessageLinks();
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            RelayFakes.Slack(slack),
            new GatewayMediaClient(new HttpClient(gateway) { BaseAddress = new Uri("http://gateway.test") }, NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slack, links),
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(new RelayOptions()),
            NullLogger<RelayWorker>.Instance);
        var message = new MessageDto("1792640099000", Conv, "8:bob", "Bob", "RichText/Html", content, 2, DateTimeOffset.UtcNow, 1792640099000,
            Attachments: attachments);

        await worker.RelayWithRetryAsync(message, new Dictionary<string, string> { [Conv] = "C1" }, null, TestContext.Current.CancellationToken);

        return slack.Requests.Single(r => r.Method == "chat.postMessage").Body;
    }

    /// <summary>Fake gateway <c>/v1/media</c>: records which URLs are fetched in which order, and returns the status code and Content-Type from a table; 502 for those not in it.</summary>
    private sealed class MediaGateway : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string ContentType)> _media = [];

        public List<string> Fetched { get; } = [];

        public (HttpStatusCode Status, string ContentType) this[string url]
        {
            get => _media[url];
            set => _media[url] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["url"]!;
            Fetched.Add(url);
            var (status, contentType) = _media.TryGetValue(url, out var canned) ? canned : (HttpStatusCode.BadGateway, "application/problem+json");
            var body = new ByteArrayContent([1, 2, 3]);
            body.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            return Task.FromResult(new HttpResponseMessage(status) { Content = body });
        }
    }
}
