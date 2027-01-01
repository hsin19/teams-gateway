using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.SlackRelay.Flows;
using TeamsGateway.SlackRelay.Gateway;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// When the outcome of a send is unknown, look for the message in the chat (ADR 0012): page back only to before the Slack message was written, and return null only when it is certainly not there.
/// A search that can't be completed (a repeated cursor, the page limit) has to throw, so the caller can't take it as "certainly not sent" and send again.
/// </summary>
public class GatewaySendClientTests
{
    // clientMessageId = Slack ts 1729834567.123456; it can't have been sent earlier than that minus the clock difference
    private const string ClientMessageId = "1729834567123456";
    private static readonly DateTimeOffset? NotBefore = SendTracker.EarliestSend(ClientMessageId);
    private const long Recent = 1729834600000;  // after the Slack message
    private const long Older = 1729000000000;   // days before the Slack message

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Not on the first page: follow nextCursor and find it on the next
    [Fact]
    public async Task Find_sent_follows_cursors_until_the_send_is_found()
    {
        var gateway = new PagedGateway(
            Page([Message("m1", Recent)], "https://teams.microsoft.com/page?token=a%2Bb"),
            Page([Message("teams-id", Recent, ClientMessageId)]));

        Assert.Equal("teams-id", (await Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct))?.Id);
        Assert.Equal(2, gateway.Requests.Count);
        Assert.Contains("limit=200", gateway.Requests[0]);
        Assert.Contains("cursor=https%3A%2F%2Fteams.microsoft.com%2Fpage%3Ftoken%3Da%252Bb", gateway.Requests[1]);
    }

    // Stop at messages older than the Slack message: it can't be further back, so a chat that goes back years needn't be paged through
    [Fact]
    public async Task Find_sent_stops_once_a_page_reaches_before_the_slack_message()
    {
        var gateway = new PagedGateway(
            Page([Message("m1", Recent), Message("m0", Older)], "c1"),
            Page([Message("teams-id", Older, ClientMessageId)]));

        Assert.Null(await Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct));
        Assert.Single(gateway.Requests);
    }

    // Teams' clock may be behind Slack's: a message before the Slack one but within the clock difference is no stopping point, since the one sent may be on the next page
    [Theory]
    [InlineData(1729834567000 - 4 * 60 * 1000)]   // within the difference
    [InlineData(1729834567000 - 5 * 60 * 1000)]   // exactly at the stopping point: doesn't count as before it
    public async Task Find_sent_keeps_paging_within_the_clock_skew_margin(long version)
    {
        var gateway = new PagedGateway(Page([Message("m1", version)], "c1"), Page([Message("teams-id", version, ClientMessageId)]));

        Assert.Equal("teams-id", (await Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct))?.Id);
        Assert.Equal(2, gateway.Requests.Count);
    }

    // A message of unknown version (0) is no stopping point: taken as very old, it would stop too early and say "certainly not there"
    [Fact]
    public async Task Find_sent_ignores_messages_without_a_version_for_the_cutoff()
    {
        var gateway = new PagedGateway(Page([Message("m1", 0)], "c1"), Page([Message("teams-id", Recent, ClientMessageId)]));

        Assert.Equal("teams-id", (await Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct))?.Id);
    }

    // An empty page is the start of the chat (the same rule as the gateway's own paging), even if it still has a cursor
    [Fact]
    public async Task Find_sent_stops_on_an_empty_page()
    {
        var gateway = new PagedGateway(Page([], "c1"), Page([Message("teams-id", Recent, ClientMessageId)]));

        Assert.Null(await Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct));
        Assert.Single(gateway.Requests);
    }

    // A repeated cursor: the search can't be completed, so don't say it is certainly not there
    [Fact]
    public async Task Find_sent_rejects_a_repeated_cursor_instead_of_claiming_the_send_is_missing()
    {
        var gateway = new PagedGateway(Page([Message("m1", Recent)], "same"), Page([Message("m2", Recent)], "same"));

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct));
    }

    // The page limit comes before the time the Slack message was written: that is an incomplete search too
    [Fact]
    public async Task Find_sent_gives_up_at_the_page_cap_without_claiming_the_send_is_missing()
    {
        var gateway = new PagedGateway(index => Page([Message($"m{index}", Recent)], $"c{index}"));

        await Assert.ThrowsAsync<InvalidDataException>(() => Client(gateway).FindSentAsync("chat", ClientMessageId, NotBefore, Ct));
        Assert.Equal(GatewaySendClient.MaxSearchPages, gateway.Requests.Count);
    }

    private static GatewaySendClient Client(PagedGateway gateway) =>
        new(new HttpClient(gateway) { BaseAddress = new Uri("http://gateway.test") }, NullLogger<GatewaySendClient>.Instance);

    private static string Message(string id, long version, string? clientMessageId = null) =>
        $$"""{"id":"{{id}}","conversationId":"chat","sequenceId":1,"time":"2026-10-28T00:00:00Z","version":{{version}}{{(clientMessageId is null ? "" : $",\"clientMessageId\":\"{clientMessageId}\"")}}}""";

    private static string Page(string[] messages, string? cursor = null) =>
        $$"""{"messages":[{{string.Join(",", messages)}}],"nextCursor":{{(cursor is null ? "null" : $"\"{cursor}\"")}}}""";

    /// <summary>Returns page n for the nth request; repeats the last page when they run out.</summary>
    private sealed class PagedGateway(Func<int, string> page) : HttpMessageHandler
    {
        public PagedGateway(params string[] pages) : this(i => pages[Math.Min(i, pages.Length - 1)])
        {
        }

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(page(Requests.Count - 1), Encoding.UTF8, "application/json"),
            });
        }
    }
}
