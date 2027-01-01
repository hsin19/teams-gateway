using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TeamsGateway.SlackRelay.Slack;

/// <summary>
/// Slack's Socket Mode (ADR 0012): the relay connects out to receive <c>app_mention</c>, edits / deletions of messages
/// (ADR 0013) and button events, so the machine it is deployed on needs no public HTTP.
/// An envelope that needs an ack gets it first (Slack wants it within 3 seconds), and then goes to
/// <see cref="ISlackEnvelopeHandler"/> in the background;
/// when Slack asks for a new connection (<c>disconnect</c>) it reconnects at once, and after any other break with a
/// backoff. Without <c>Relay:Slack:AppToken</c> it does not connect, and the relay only relays.
/// Slack's SDK does not work under Native AOT, hence its own <see cref="ClientWebSocket"/>.
/// </summary>
public sealed class SlackSocketMode(SlackClient slack, ISlackEnvelopeHandler handler, IOptions<RelayOptions> options, ILogger<SlackSocketMode> logger)
    : BackgroundService, ISlackSocket
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private volatile bool _connected;

    /// <summary>Connected, and Slack's hello has arrived (for <c>/health</c>).</summary>
    public bool Connected => _connected;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var appToken = options.Value.Slack.AppToken;
        if (string.IsNullOrWhiteSpace(appToken))
        {
            logger.LogInformation("Relay:Slack:AppToken is not set; sending from Slack to Teams is off");
            return;
        }

        await ReconnectAsync(token => ConnectAsync(appToken, token), Task.Delay, ct);
    }

    /// <summary>
    /// Connects once and receives until the connection ends; true = Slack asks for a new connection. False when there
    /// is no URL to be had.
    /// </summary>
    private async Task<bool> ConnectAsync(string appToken, CancellationToken ct)
    {
        if (await slack.OpenSocketAsync(appToken, ct) is not { } url)
            return false;
        using var ws = new ClientWebSocket();
        // Slack's connection is now and then half dead without closing: send pings ourselves, and break off when no
        // pong comes, for the outer loop to reconnect.
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        await ws.ConnectAsync(url, ct);
        return await ReceiveAsync(ws, ct);
    }

    /// <summary>
    /// Keeps reconnecting; <paramref name="wait"/> is the wait between two connections (replaced in tests).
    /// </summary>
    internal async Task ReconnectAsync(
        Func<CancellationToken, Task<bool>> connect, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken ct)
    {
        var backoff = MinBackoff;
        while (!ct.IsCancellationRequested)
        {
            var refresh = false;
            var greeted = false;
            try
            {
                refresh = await connect(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Slack Socket Mode connection dropped; reconnecting");
            }
            finally
            {
                greeted = _connected;
                _connected = false;
            }

            if (greeted)
                backoff = MinBackoff;
            if (refresh)
                continue;
            await wait(backoff, ct);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>
    /// Receives until the connection ends; true = Slack asks for a new connection (reconnect at once), false = the
    /// other side closed it.
    /// </summary>
    internal async Task<bool> ReceiveAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        while (ws.State == WebSocketState.Open)
        {
            buffer.ResetWrittenCount();
            ValueWebSocketReceiveResult result;
            do
            {
                // One envelope may come in several frames.
                result = await ws.ReceiveAsync(buffer.GetMemory(8 * 1024), ct);
                buffer.Advance(result.Count);
            } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

            if (result.MessageType == WebSocketMessageType.Close)
                return false;
            if (Parse(buffer.WrittenSpan) is not { } envelope)
                continue;

            switch (envelope.Type)
            {
                case "hello":
                    _connected = true;
                    logger.LogInformation("Connected to Slack Socket Mode");
                    break;
                case "disconnect":
                    logger.LogInformation("Slack asked to reconnect Socket Mode ({Reason})", envelope.Reason);
                    await CloseQuietlyAsync(ws);
                    return true;
                default:
                    if (envelope.EnvelopeId is { } id)
                        await ws.SendAsync(Ack(id), WebSocketMessageType.Text, endOfMessage: true, ct);
                    // Exceptions are caught and logged in HandleAsync.
                    _ = Task.Run(() => handler.HandleAsync(envelope, ct), ct);
                    break;
            }
        }
        return false;
    }

    internal static SocketEnvelope? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, SlackJsonContext.Default.SocketEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static byte[] Ack(string envelopeId) => JsonSerializer.SerializeToUtf8Bytes(new SocketAck(envelopeId), SlackJsonContext.Default.SocketAck);

    private static async Task CloseQuietlyAsync(WebSocket ws)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconnecting", timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // A new connection is coming, so it does not matter if the old one does not close cleanly.
        }
    }
}

/// <summary>
/// Handles the envelopes Socket Mode receives. Nobody waits for the result, so it has to deal with exceptions itself;
/// several may run at once.
/// </summary>
public interface ISlackEnvelopeHandler
{
    Task HandleAsync(SocketEnvelope envelope, CancellationToken ct);
}

/// <summary>Whether Socket Mode is connected (for <c>/health</c>; replaced by a fake in tests).</summary>
public interface ISlackSocket
{
    bool Connected { get; }
}
