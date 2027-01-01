using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>SSE over HTTP: reconnecting with Last-Event-ID replays what was missed, then goes live. Events come from the real ingest path, without touching Teams.</summary>
public sealed class EventsEndpointTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Reconnect_replays_after_last_event_id_then_streams_live()
    {
        var ct = TestContext.Current.CancellationToken;
        var conv = $"19:sse-{Guid.NewGuid():N}@thread.v2";
        var prefix = Guid.NewGuid().ToString("N");

        await using var scope = fx.Services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            db.Conversations.Add(new Conversation { Id = conv, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        var ingestor = scope.ServiceProvider.GetRequiredService<MessageIngestor>();
        MessageDto Msg(string id, long version, string content) =>
            new($"{prefix}-{id}", conv, "8:me", "me", "Text", content, 1, DateTimeOffset.UtcNow, version);

        await ingestor.UpsertAsync(Msg("a", 1, "A"), "{}", publish: true, ct);
        await ingestor.UpsertAsync(Msg("b", 1, "B"), "{}", publish: true, ct);
        await ingestor.UpsertAsync(Msg("a", 2, "A 改過"), "{}", publish: true, ct);
        long firstSeq;
        await using (var db = await factory.CreateDbContextAsync(ct))
            firstSeq = await db.PublishedEvents.Where(e => e.ConversationId == conv).MinAsync(e => e.Seq, ct);

        var client = await fx.CreateApiClientAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?chats={Uri.EscapeDataString(conv)}");
        req.Headers.Add("Last-Event-ID", firstSeq.ToString());
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        resp.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(timeout.Token));

        // Replay: B and the edit of A, which came after the first event, in sequence
        var b = await NextAsync(reader, timeout.Token);
        var edit = await NextAsync(reader, timeout.Token);
        Assert.Equal(($"{prefix}-b", firstSeq + 1), (b.Message.Id, b.Seq));
        Assert.Equal(($"{prefix}-a", firstSeq + 2, "A 改過"), (edit.Message.Id, edit.Seq, edit.Message.Content));

        // Then live
        await ingestor.UpsertAsync(Msg("c", 1, "C"), "{}", publish: true, ct);
        var live = await NextAsync(reader, timeout.Token);
        Assert.Equal(($"{prefix}-c", firstSeq + 3), (live.Message.Id, live.Seq));
    }

    // A reaction is a reaction event on SSE, not a message
    [Fact]
    public async Task Reactions_stream_as_reaction_events()
    {
        var ct = TestContext.Current.CancellationToken;
        var conv = $"19:react-{Guid.NewGuid():N}@thread.v2";
        var id = Guid.NewGuid().ToString("N");
        await using var scope = fx.Services.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            db.Conversations.Add(new Conversation { Id = conv, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        var ingestor = scope.ServiceProvider.GetRequiredService<MessageIngestor>();
        var message = new MessageDto(id, conv, "8:me", "me", "Text", "hi", 1, DateTimeOffset.UtcNow, 1);
        await ingestor.UpsertAsync(message, "{}", publish: true, ct);
        long messageSeq;
        await using (var db = await factory.CreateDbContextAsync(ct))
            messageSeq = await db.PublishedEvents.Where(e => e.MessageId == id).MinAsync(e => e.Seq, ct);
        await ingestor.UpsertAsync(message with { Version = 2 },
            """{"properties":{"emotions":[{"key":"1f440_eyes","users":[{"mri":"8:me","time":1792640000000}]}]}}""", publish: true, ct);

        var client = await fx.CreateApiClientAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/v1/events?chats={Uri.EscapeDataString(conv)}");
        req.Headers.Add("Last-Event-ID", messageSeq.ToString());
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(timeout.Token));

        string? line;
        do
            line = await reader.ReadLineAsync(timeout.Token);
        while (line is not null && !line.StartsWith("event: ", StringComparison.Ordinal));
        Assert.Equal("event: reaction", line);
        var data = JsonSerializer.Deserialize<ReactionDto>((await reader.ReadLineAsync(timeout.Token))!["data: ".Length..], Web)!;
        Assert.Equal((id, "1f440_eyes", "8:me", "me", true), (data.MessageId, data.Emoji, data.UserMri, data.UserName, data.Added));
    }

    [Fact]
    public async Task Idle_stream_sends_heartbeats()
    {
        var ct = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var client = await fx.CreateApiClientAsync(ct);

        using var resp = await client.GetAsync($"/v1/events?chats=19:idle-{Guid.NewGuid():N}@thread.v2", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(timeout.Token));

        string? line;
        do
            line = await reader.ReadLineAsync(timeout.Token);
        while (line is not null && line != ": ping");
        Assert.Equal(": ping", line);
    }

    [Fact]
    public async Task Revoking_the_key_ends_the_stream()
    {
        // A long-lived connection is only checked against its key when it connects: after a revocation it has to close at the next heartbeat
        var ct = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var (keyId, apiKey) = await fx.CreateApiKeyAsync(ct);

        using var resp = await fx.ApiClient(apiKey).GetAsync("/v1/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": ok", await reader.ReadLineAsync(timeout.Token));

        (await fx.CreateAdminClient().DeleteAsync($"/admin/api-keys/{keyId}", timeout.Token)).EnsureSuccessStatusCode();

        while (await reader.ReadLineAsync(timeout.Token) is not null)
        {
        }
    }

    [Fact]
    public async Task Stopping_the_app_ends_open_streams()
    {
        // SSE has to end when the program shuts down: otherwise Kestrel waits for the connection until ShutdownTimeout (30 seconds by default),
        // while Aspire's stop / rebuild gives up after about 10. Only the real Kestrel waits for requests in progress (TestServer doesn't), so the fixture isn't shared
        var ct = TestContext.Current.CancellationToken;
        await using var app = new GatewayAppFixture();
        app.UseKestrel();
        app.StartServer();
        var client = await app.CreateApiClientAsync(ct);

        using var resp = await client.GetAsync("/v1/events", HttpCompletionOption.ResponseHeadersRead, ct);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
        Assert.Equal(": ok", await reader.ReadLineAsync(ct));

        var stopwatch = Stopwatch.StartNew();
        await app.DisposeAsync();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Shutdown took {stopwatch.Elapsed.TotalSeconds:F1}s");
    }

    private static async Task<(long Seq, MessageDto Message)> NextAsync(StreamReader reader, CancellationToken ct)
    {
        long? seq = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("id: ", StringComparison.Ordinal))
                seq = long.Parse(line["id: ".Length..]);
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
                return (seq!.Value, JsonSerializer.Deserialize<MessageDto>(line["data: ".Length..], Web)!);
        }
        throw new InvalidOperationException("The SSE stream ended early");
    }
}
