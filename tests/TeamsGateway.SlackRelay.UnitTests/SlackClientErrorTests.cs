using System.Net;
using System.Text;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// When Slack rate limits or is down, the body isn't always JSON. Every call has to look at the status code first (<c>SlackClient.ReadAsync</c>):
/// an exception from parsing counts as an error that retrying can't fix, and the message would be given up.
/// </summary>
public class SlackClientErrorTests
{
    private static readonly Dictionary<string, Func<SlackClient, CancellationToken, Task>> Calls = new()
    {
        ["post"] = (s, ct) => s.PostMessageAsync("C1", "hi", null, null, [], ct),
        ["update"] = (s, ct) => s.UpdateMessageAsync("C1", "1.2", "hi", "1", 1, [], ct),
        ["archive"] = (s, ct) => s.PostArchiveAsync("C1", "1.2", "hi", [], "1", 1, ct),
        ["edit note"] = (s, ct) => s.PostEditNoteAsync("C1", "1.2", "hi", [], "1", 1, ct),
        ["reaction note"] = (s, ct) => s.PostReactionNoteAsync("C1", "1.2", "hi", 1, ct),
        ["ephemeral"] = (s, ct) => s.PostEphemeralAsync("C1", "U1", "hi", null, null, ct),
        ["upload"] = (s, ct) => s.UploadFileAsync([1], "a.png", ct),
        ["permalink"] = (s, ct) => s.GetPermalinkAsync("C1", "1.2", ct),
        ["react"] = (s, ct) => s.ReactAsync("C1", "1.2", "eyes", true, ct),
        ["who am I"] = (s, ct) => s.GetBotIdentityAsync(ct),
        ["one message"] = (s, ct) => s.GetMessageAsync("C1", "1.2", null, ct),
        ["reactions"] = (s, ct) => s.GetReactionsAsync("C1", "1.2", ct),
        ["user name"] = (s, ct) => s.GetUserNameAsync("U1", ct),
        ["channel name"] = (s, ct) => s.GetChannelNameAsync("C1", ct),
        ["open socket"] = (s, ct) => s.OpenSocketAsync("xapp-1", ct),
        ["relayed"] = (s, ct) => s.ReadRelayedAsync("C1", 0, null, ct, throwIfTransient: true),
        ["reaction seqs"] = (s, ct) => s.ReadReactionSeqsAsync("C1", "1.2", null, ct),
        ["archived version"] = (s, ct) => s.ReadArchivedVersionAsync("C1", "1.2", "1", null, ct),
        ["edit note version"] = (s, ct) => s.ReadEditNoteVersionAsync("C1", "1.2", "1", null, ct),
    };

    public static TheoryData<string, HttpStatusCode> Failures()
    {
        var data = new TheoryData<string, HttpStatusCode>();
        foreach (var call in Calls.Keys)
        {
            data.Add(call, HttpStatusCode.ServiceUnavailable);
            data.Add(call, HttpStatusCode.TooManyRequests);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Html_error_page_is_reported_as_transient(string call, HttpStatusCode status)
    {
        var ex = await Assert.ThrowsAsync<SlackTransientException>(() => Calls[call](RelayFakes.Slack(new Html(status)), TestContext.Current.CancellationToken));

        Assert.Equal(status == HttpStatusCode.TooManyRequests, ex.RateLimited);
        Assert.False(ex.Reported);
    }

    // The backfill at startup uses whatever it gets: neither a channel the bot wasn't added to nor a failure halfway may waste what was read before
    [Fact]
    public async Task Startup_calls_carry_on_without_throwing()
    {
        var slack = RelayFakes.Slack(new Html(HttpStatusCode.ServiceUnavailable));
        var ct = TestContext.Current.CancellationToken;

        await slack.JoinChannelAsync("C1", ct);

        Assert.Empty(await slack.ReadRelayedAsync("C1", 0, null, ct));
        Assert.Null(await slack.ReadNewestRelayedAsync("C1", null, ct));
    }

    private sealed class Html(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("<html>down</html>", Encoding.UTF8, "text/html") });
    }
}
