using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.SlackRelay;
using TeamsGateway.SlackRelay.Gateway;

namespace TeamsGateway.SlackRelay.UnitTests;

public class GatewayEventStreamTests
{
    // Two message events with an event of another kind in between, and broken JSON at the end
    private const string SseBody =
        "id: 7\n" +
        "event: message\n" +
        "data: {\"id\":\"100\",\"conversationId\":\"19:x@thread.v2\",\"from\":\"8:me\",\"fromName\":\"Me\",\"type\":\"Text\",\"content\":\"hi\",\"sequenceId\":1,\"time\":\"2026-10-21T00:00:00+00:00\"}\n" +
        "\n" +
        "event: presence\n" +
        "data: {\"ignored\":true}\n" +
        "\n" +
        "id: 8\n" +
        "event: message\n" +
        "data: {\"id\":\"101\",\"conversationId\":\"19:x@thread.v2\",\"content\":\"second\",\"sequenceId\":2,\"time\":\"2026-10-21T00:00:01+00:00\"}\n" +
        "\n" +
        "event: message\n" +
        "data: not-json\n" +
        "\n";

    [Fact]
    public async Task Parses_message_events_skips_others_and_bad_json()
    {
        var http = new HttpClient(new StubHandler(SseBody)) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance);

        var events = new List<StreamEvent>();
        await foreach (var evt in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
            events.Add(evt);
        var messages = events.Select(e => e.Message!).ToList();

        Assert.Equal(["7", "8"], events.Select(e => e.Id)); // the SSE id is the event's sequence number, which resuming uses
        Assert.Equal(["100", "101"], messages.Select(m => m.Id));
        Assert.Equal("hi", messages[0].Content);
        Assert.Equal("Me", messages[0].FromName);
        Assert.Equal("second", messages[1].Content);
    }

    // afterMessage is only sent right after a restart, without a sequence number; with one, only the number is used
    [Theory]
    [InlineData(null, "1792640000000", "/v1/events?chats=19%3Ax%40thread.v2&afterMessage=1792640000000")]
    [InlineData("42", "1792640000000", "/v1/events?chats=19%3Ax%40thread.v2")]
    [InlineData(null, null, "/v1/events?chats=19%3Ax%40thread.v2")]
    public async Task Resume_parameters(string? lastEventId, string? afterMessage, string expectedPathAndQuery)
    {
        var handler = new StubHandler("");
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance);

        await foreach (var _ in stream.ConnectAsync("19:x@thread.v2", lastEventId, afterMessage, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(expectedPathAndQuery, handler.LastRequest!.RequestUri!.PathAndQuery);
        Assert.Equal(lastEventId, handler.LastRequest.Headers.TryGetValues("Last-Event-ID", out var v) ? v.Single() : null);
    }

    [Fact]
    public async Task Parses_reaction_events()
    {
        const string body =
            "id: 9\nevent: reaction\n" +
            "data: {\"messageId\":\"100\",\"conversationId\":\"19:x@thread.v2\",\"emoji\":\"1f440_eyes\",\"userMri\":\"8:alice\",\"userName\":\"Alice\",\"added\":true,\"time\":\"2026-10-22T00:00:00+00:00\",\"count\":1}\n\n";
        var http = new HttpClient(new StubHandler(body)) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance);

        var events = new List<StreamEvent>();
        await foreach (var evt in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
            events.Add(evt);

        var reaction = Assert.Single(events);
        Assert.Equal("9", reaction.Id);
        Assert.Null(reaction.Message);
        Assert.Equal(("100", "1f440_eyes", "Alice", true, 1), (reaction.Reaction!.MessageId, reaction.Reaction.Emoji, reaction.Reaction.UserName, reaction.Reaction.Added, reaction.Reaction.Count));
    }

    [Fact]
    public async Task Silent_connection_times_out_instead_of_hanging()
    {
        // Half-open TCP: no data, but no disconnect either. Without a timeout ReadLineAsync hangs forever and the relay never reconnects
        var http = new HttpClient(new SilentHandler()) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance, idleTimeout: TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public async Task Slow_consumer_does_not_trip_the_idle_timeout()
    {
        // Handling a message (uploading an image to Slack, say) takes longer than the timeout: that must not count as silence from the gateway
        var http = new HttpClient(new ChunkedHandler(SseBody.Split("\n\n").Select(e => e + "\n\n").ToArray()))
        {
            BaseAddress = new Uri("http://localhost"),
        };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance, idleTimeout: TimeSpan.FromMilliseconds(200));

        var ids = new List<string?>();
        await foreach (var evt in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
        {
            ids.Add(evt.Id);
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        Assert.Equal(["7", "8"], ids);
    }

    // /health reads this: it is true only from connecting until the stream ends (closed by the other side, timed out, or no longer read)
    [Fact]
    public async Task Connected_only_while_the_stream_is_open()
    {
        var http = new HttpClient(new StubHandler(SseBody)) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance);
        Assert.False(stream.Connected);

        var seen = new List<bool>();
        await foreach (var _ in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
            seen.Add(stream.Connected);

        Assert.Equal([true, true], seen);
        Assert.False(stream.Connected);
    }

    // It also has to go back to false after a half-dead connection times out with an exception, or /health would keep saying connected
    [Fact]
    public async Task Not_connected_after_the_idle_timeout()
    {
        var http = new HttpClient(new SilentHandler()) { BaseAddress = new Uri("http://localhost") };
        var stream = new GatewayEventStream(http, NullLogger<GatewayEventStream>.Instance, idleTimeout: TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in stream.ConnectAsync(null, null, null, TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.False(stream.Connected);
    }

    /// <summary>Gives one chunk per ReadAsync (one per SSE event) and then ends; honors cancellation.</summary>
    private sealed class ChunkedHandler(string[] chunks) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ChunkStream(chunks.Select(Encoding.UTF8.GetBytes))),
            });
    }

    private sealed class ChunkStream(IEnumerable<byte[]> chunks) : NeverStream
    {
        private readonly Queue<byte[]> _chunks = new(chunks);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_chunks.TryDequeue(out var chunk))
                return ValueTask.FromResult(0);
            chunk.CopyTo(buffer);
            return ValueTask.FromResult(chunk.Length);
        }
    }

    private sealed class SilentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NeverStream()) });
    }

    /// <summary>A read waits until it is cancelled.</summary>
    private class NeverStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            });
        }
    }
}
