using System.Buffers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// A message Trouter pushed to the gateway: new or edited, of any type (<see cref="MessageTypes"/>). Whether to take it
/// is up to whoever handles it.
/// </summary>
public sealed record IncomingMessage(MessageDto Message, string? ThreadTopic, string RawJson);

/// <summary>
/// Connects to the Trouter WebSocket itself, without a browser, registers for pushes and receives new messages. See
/// spike/FINDINGS.md, "Real-time events", and spike/trouter_client.py.
/// One <see cref="RunAsync"/> runs one connection until it breaks or is canceled; reconnecting is up to
/// TrouterBackgroundService.
/// </summary>
public sealed class TrouterClient(
    SkypeTokenProvider tokens,
    IHttpClientFactory httpFactory,
    ILogger<TrouterClient> logger)
{
    private const string TrouterUrl = "wss://go.trouter.skype.com/v4/c";
    private const string RegistrarUrl = "https://edge.skype.com/registrar/prod/v2/registrations";
    internal static readonly string ClientInfo = JsonSerializer.Serialize(
        new TrouterClientInfo("2026.39.01.1", "TeamsCDL", "", TeamsAuthConstants.ClientVersion), TeamsJsonContext.Default.TrouterClientInfo);

    // Once it expires without a renewal, Teams stops pushing while the connection itself is still alive, which
    // keepalive cannot notice.
    private static readonly TimeSpan RegistrationTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan RenewInterval = RegistrationTtl * 2 / 3;

    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _seq;
    private string? _surl;

    public async Task RunAsync(Func<IncomingMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        _surl = null;
        var token = await tokens.GetAsync(ct);
        var epid = Guid.NewGuid().ToString();
        var query = $"?tc={Uri.EscapeDataString(ClientInfo)}&timeout=40&epid={epid}" +
                    $"&cor_id={Guid.NewGuid()}&con_num={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_0";

        using var ws = new ClientWebSocket();
        // Notices half-open, dead connections: sends a WS ping regularly, and aborts when no pong comes back, so
        // ReceiveAsync throws → reconnects.
        // Without this, when TCP breaks silently, ReceiveAsync would hang forever, neither receiving nor reconnecting.
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        await ws.ConnectAsync(new Uri(TrouterUrl + query), ct);
        logger.LogInformation("Trouter connected");

        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ping = PingLoopAsync(ws, pingCts.Token);
        var renew = RenewRegistrationLoopAsync(ws, epid, pingCts.Token);
        try
        {
            await ReceiveLoopAsync(ws, token.Token, epid, onMessage, ct);
        }
        finally
        {
            await pingCts.CancelAsync();
            await ping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await renew.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Renews the push registration regularly before it expires. When that fails it aborts the connection, so the
    /// background service reconnects (which registers again).
    /// </summary>
    private async Task RenewRegistrationLoopAsync(ClientWebSocket ws, string epid, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RenewInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_surl is not { } surl)
                continue; // trouter.connected has not arrived yet

            try
            {
                var token = await tokens.GetAsync(ct);
                var status = await RegisterAsync(token.Token, epid, surl, ct);
                if (status is >= 200 and < 300)
                {
                    logger.LogInformation("Trouter push registration renewed: HTTP {Status}", status);
                    continue;
                }
                logger.LogWarning("Trouter push registration renewal got HTTP {Status}; reconnecting", status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Trouter push registration renewal failed; reconnecting");
            }
            ws.Abort();
            return;
        }
    }

    internal async Task ReceiveLoopAsync(WebSocket ws, string skypeToken, string epid, Func<IncomingMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var message = new ArrayBufferWriter<byte>();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            if (await ReceiveTextAsync(ws, buffer, message, ct) is not { } frame)
            {
                logger.LogInformation("Trouter closed the connection: {Status}", ws.CloseStatus);
                return;
            }
            try
            {
                await HandleFrameAsync(ws, frame, skypeToken, epid, onMessage, ct);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
            {
                logger.LogWarning(ex, "Could not parse a Trouter frame; skipping it: {Frame}", frame.Length <= 300 ? frame : frame[..300]);
            }
        }
    }

    /// <summary>
    /// Receives one whole WebSocket message (possibly in several fragments) before decoding it as UTF-8 at once;
    /// returns null when the other side closes.
    /// </summary>
    internal static async Task<string?> ReceiveTextAsync(WebSocket ws, byte[] buffer, ArrayBufferWriter<byte> message, CancellationToken ct)
    {
        message.ResetWrittenCount();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            message.Write(buffer.AsSpan(0, result.Count));
        } while (!result.EndOfMessage);
        return Encoding.UTF8.GetString(message.WrittenSpan);
    }

    private async Task HandleFrameAsync(WebSocket ws, string frame, string skypeToken, string epid, Func<IncomingMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        if (frame == "1::")
        {
            await SendAsync(ws, $"5:{NextSeq()}+::" + AuthenticateJson(skypeToken), ct);
            return;
        }
        if (frame.StartsWith("5:", StringComparison.Ordinal))
        {
            using var payload = JsonDocument.Parse(frame[(frame.IndexOf("::", StringComparison.Ordinal) + 2)..]);
            var name = payload.RootElement.GetProperty("name").GetString();
            if (name == "trouter.connected")
            {
                var surl = payload.RootElement.GetProperty("args")[0].GetProperty("surl").GetString()!;
                _surl = surl;
                var status = await RegisterAsync(skypeToken, epid, surl, ct);
                if (status is >= 200 and < 300)
                    logger.LogInformation("Trouter push registration: HTTP {Status}", status);
                else
                    logger.LogWarning("Trouter push registration got HTTP {Status}; no pushes will arrive, relying on polling", status);
            }
            else if (name == "trouter.message_loss")
            {
                var args = payload.RootElement.GetProperty("args");
                await SendAsync(ws, $"5:{NextSeq()}+::" + MessageLossAckJson(args), ct);
            }
            return;
        }
        if (frame.StartsWith("3:::", StringComparison.Ordinal))
        {
            await HandlePushAsync(ws, frame[4..], onMessage, ct);
        }
    }

    private async Task HandlePushAsync(WebSocket ws, string json, Func<IncomingMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        using var req = JsonDocument.Parse(json);
        var root = req.RootElement;
        var id = root.GetProperty("id").GetInt64();
        var trouterRequest = root.TryGetProperty("headers", out var h) && h.TryGetProperty("trouter-request", out var tr) ? tr.GetString() : "";

        try
        {
            await DispatchPushAsync(root, onMessage, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Handling a Trouter push failed; skipping it (polling will catch up)");
        }

        await SendAsync(ws, "3:::" + PushAckJson(id, trouterRequest ?? ""), ct);
    }

    internal static string AuthenticateJson(string skypeToken) => JsonSerializer.Serialize(
        new TrouterAuthenticate("user.authenticate", [new TrouterAuthArgs(new() { ["X-Skypetoken"] = skypeToken })]),
        TeamsJsonContext.Default.TrouterAuthenticate);

    internal static string MessageLossAckJson(JsonElement args) => JsonSerializer.Serialize(
        new TrouterMessageLossAck("trouter.processed_message_loss", args), TeamsJsonContext.Default.TrouterMessageLossAck);

    internal static string PushAckJson(long id, string trouterRequest) => JsonSerializer.Serialize(
        new TrouterPushAck(id, 200, new() { ["trouter-request"] = trouterRequest, ["trouter-client"] = "{\"cd\":1}" }, ""),
        TeamsJsonContext.Default.TrouterPushAck);

    private static async Task DispatchPushAsync(JsonElement root, Func<IncomingMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        if (!root.TryGetProperty("body", out var bodyEl) || bodyEl.GetString() is not { } body || !body.StartsWith('{'))
            return;
        using var envelope = JsonDocument.Parse(body);
        var env = envelope.RootElement;
        var resourceType = env.TryGetProperty("resourceType", out var rt) ? rt.GetString() : null;
        if (resourceType is "NewMessage" or "MessageUpdate" or "EditMessage" && env.TryGetProperty("resource", out var resource))
        {
            var conversationId = resource.TryGetProperty("to", out var to) ? to.GetString() : null;
            var dto = conversationId is null ? null : ChatsvcClient.ParseMessage(resource, conversationId);
            if (dto is not null)
            {
                var topic = resource.TryGetProperty("threadtopic", out var tt) ? tt.GetString() : null;
                await onMessage(new IncomingMessage(dto, topic, resource.GetRawText()), ct);
            }
        }
    }

    private async Task PingLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                if (ws.State == WebSocketState.Open)
                    await SendAsync(ws, $"5:{NextSeq()}+::{{\"name\":\"ping\"}}", ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Registers twice, as the web version's worker does: the ordinary <c>TeamsCDLWebWorker_2.7</c>, and GoldenGate's
    /// double registration (<c>_2.3</c>, a registrationId ending in <c>_GG</c>, an empty productContext, a path without
    /// a trailing slash).
    /// Returns the worse HTTP status of the two (it only succeeded when both are 2xx).
    /// </summary>
    internal async Task<int> RegisterAsync(string skypeToken, string epid, string surl, CancellationToken ct)
    {
        var main = await PostRegistrationAsync(skypeToken, MainRegistration(epid, surl), ct);
        var goldenGate = await PostRegistrationAsync(skypeToken, GoldenGateRegistration(epid, surl), ct);
        return main is >= 200 and < 300 ? goldenGate : main;
    }

    internal static RegistrationRequest MainRegistration(string epid, string surl) => Registration(
        new TrouterClientDescription("TeamsCDLWebWorker", "", "en-US", "chrome", "TeamsCDLWebWorker_2.7", TeamsAuthConstants.ClientVersion, "TFL"),
        epid, surl);

    internal static RegistrationRequest GoldenGateRegistration(string epid, string surl) => Registration(
        new TrouterClientDescription("TeamsCDLWebWorker", "", "", "chrome", "TeamsCDLWebWorker_2.3", TeamsAuthConstants.ClientVersion, ""),
        $"{epid}_GG", surl.TrimEnd('/'));

    private static RegistrationRequest Registration(TrouterClientDescription client, string registrationId, string path) =>
        new(client, registrationId, NodeId: "", new RegistrationTransports([new TrouterTransport(Context: "", path, Ttl: (int)RegistrationTtl.TotalSeconds)]));

    private async Task<int> PostRegistrationAsync(string skypeToken, RegistrationRequest body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RegistrarUrl)
        {
            Content = JsonContent.Create(body, TeamsJsonContext.Default.RegistrationRequest),
        };
        request.Headers.TryAddWithoutValidation("X-Skypetoken", skypeToken);
        request.Headers.TryAddWithoutValidation("X-MS-Migration", "True");
        using var resp = await httpFactory.CreateClient().SendAsync(request, ct);
        return (int)resp.StatusCode;
    }

    private async Task SendAsync(WebSocket ws, string text, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private int NextSeq() => Interlocked.Increment(ref _seq);
}
