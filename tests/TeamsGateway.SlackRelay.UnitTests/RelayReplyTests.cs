using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// A reply to a relayed message: the first line is "*Bob* replied to Alice" (the name links back to the quoted message, without a colon) and the content is on the next line.
/// Teams can quote several messages at once, and each one has to be linked. The contents are made up.
/// </summary>
public class RelayReplyTests
{
    private const string Conv = "19:x@thread.v2";

    private static string QuoteHtml(string id, string author, string preview, string? mri = null) =>
        $"<blockquote itemscope=\"\" itemtype=\"http://schema.skype.com/Reply\" itemid=\"{id}\">" +
        $"<strong itemprop=\"mri\" itemid=\"{mri ?? $"8:{author.ToLowerInvariant()}"}\">{author}</strong><span itemprop=\"time\" itemid=\"{id}\"></span>" +
        $"<p itemprop=\"preview\">{preview}</p></blockquote>";

    [Fact]
    public async Task Single_reply_header_reads_name_then_reply_link()
    {
        var text = await RelayAsync(QuoteHtml("100", "Alice", "hello") + "<p>thanks</p>", ("100", "111.100"));

        Assert.Equal($"*Bob* replied to <{RecordingSlack.Permalink("111.100")}|Alice>\nthanks", text);
    }

    [Fact]
    public async Task Every_quoted_message_gets_a_link()
    {
        var text = await RelayAsync(
            QuoteHtml("100", "Alice", "123") + "<p></p>" + QuoteHtml("200", "Carol", "456") + "<p>789</p>",
            ("100", "111.100"), ("200", "111.200"));

        Assert.Equal($"*Bob* replied to <{RecordingSlack.Permalink("111.100")}|Alice>, <{RecordingSlack.Permalink("111.200")}|Carol>\n789", text);
    }

    // One of the quoted messages was never relayed: those that were get a link, and the other is still drawn as a blockquote
    [Fact]
    public async Task Unrelayed_quote_stays_a_blockquote()
    {
        var text = await RelayAsync(
            QuoteHtml("100", "Alice", "123") + "<p></p>" + QuoteHtml("200", "Carol", "456") + "<p>789</p>",
            ("100", "111.100"));

        Assert.Equal($"*Bob* replied to <{RecordingSlack.Permalink("111.100")}|Alice>\n> *Carol*\n> 456\n789", text);
    }

    // Teams fills in the author's name in the quote's HTML (it really has been "Display Name"): look the real name up by MRI, as Teams itself does
    [Fact]
    public async Task Quoting_yourself_shows_your_name_not_the_html_one()
    {
        var text = await RelayAsync(QuoteHtml("100", "Display Name", "123", mri: "8:bob") + "<p>789</p>", ("100", "111.100"));

        Assert.Equal($"*Bob* replied to <{RecordingSlack.Permalink("111.100")}|Bob>\n789", text);
    }

    [Fact]
    public async Task Quoted_author_seen_earlier_is_resolved_by_mri()
    {
        var text = await RelayAsync(
            QuoteHtml("100", "Display Name", "123", mri: "8:alice") + QuoteHtml("200", "Display Name", "456", mri: "8:alice") + "<p>789</p>",
            relayed: [("100", "111.100")],
            earlierSenders: [("8:alice", "Alice Chen")]);

        // Both those with a link and those never relayed, drawn as a blockquote, use the name that was looked up
        Assert.Equal($"*Bob* replied to <{RecordingSlack.Permalink("111.100")}|Alice Chen>\n> *Alice Chen*\n> 456\n789", text);
    }

    private static Task<string?> RelayAsync(string content, params (string TeamsId, string Ts)[] relayed) =>
        RelayAsync(content, relayed, earlierSenders: []);

    /// <summary>
    /// Relays one of Bob's replies and returns the text posted to Slack. <paramref name="relayed"/> is what has been relayed already (Teams id, Slack ts);
    /// <paramref name="earlierSenders"/> are people who spoke before (a message without a route is relayed for each first, so the relay remembers the name).
    /// </summary>
    private static async Task<string?> RelayAsync(
        string content, (string TeamsId, string Ts)[] relayed, (string Mri, string Name)[] earlierSenders)
    {
        var slack = new RecordingSlack();
        var links = new MessageLinks();
        foreach (var (teamsId, ts) in relayed)
            links.Remember(teamsId, "C1", ts, "*Someone*:\nquoted", long.Parse(teamsId));
        var worker = new RelayWorker(
            new SseEventSource(new GatewayEventStream(new HttpClient(), NullLogger<GatewayEventStream>.Instance), NullLogger<SseEventSource>.Instance),
            new SlackClient(new HttpClient(slack) { BaseAddress = new Uri("https://slack.com/api/") }, NullLogger<SlackClient>.Instance),
            new GatewayMediaClient(new HttpClient(), NullLogger<GatewayMediaClient>.Instance),
            links,
            RelayFakes.Sends(slack, links),
            RelayFakes.Bot(slack),
            RelayFakes.Account(),
            Options.Create(new RelayOptions()),
            NullLogger<RelayWorker>.Instance);
        var routes = new Dictionary<string, string> { [Conv] = "C1" };
        var ct = TestContext.Current.CancellationToken;
        foreach (var (mri, name) in earlierSenders)
            await worker.RelayWithRetryAsync(
                new MessageDto("1792630000000", "19:unrouted@thread.v2", mri, name, "Text", "hi", 1, DateTimeOffset.UtcNow, 1792630000000), routes, null, ct);
        var reply = new MessageDto("1792640099000", Conv, "8:bob", "Bob", "RichText/Html", content, 2, DateTimeOffset.UtcNow, 1792640099000);

        await worker.RelayWithRetryAsync(reply, routes, null, ct);

        return slack.Requests.Single(r => r.Method == "chat.postMessage").Body.GetProperty("text").GetString();
    }
}
