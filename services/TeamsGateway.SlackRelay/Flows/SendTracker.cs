using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Formatting;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay.Flows;

/// <summary>
/// The messages sent from Slack to Teams (ADR 0012). Before sending, clientMessageId → the Slack message is registered,
/// so that it is recognized as our own when Teams pushes it back (the push may arrive before the API responds); the
/// status emoji on that message (⏳ sending / sent / ⚠️ failed) are switched here too.
/// Sending (<see cref="SlackSender"/>) and relaying (<see cref="RelayWorker"/>) use it at the same time, so all of its
/// state has to allow concurrent access.
/// </summary>
public sealed class SendTracker(SlackClient slack, SlackBotIdentity bot, MessageLinks links, IOptions<RelayOptions> options, ILogger<SendTracker> logger)
{
    private const string DefaultSentEmoji = RelayOptions.SlackSettings.DefaultSentEmoji;
    internal const string SendingEmoji = "hourglass_flowing_sand";
    internal const string FailedEmoji = "warning";

    /// <summary>
    /// How much earlier than the Teams message the ts from a clientMessageId may be (the time between @bot and pressing
    /// Send); anything earlier is taken for a Teams client's own random number.
    /// </summary>
    internal static readonly TimeSpan MaxSendDelay = TimeSpan.FromHours(24);

    // The two clocks may differ a little.
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    // How long a registration is kept: the push usually comes in less than a second; it stays longer so that it is
    // still known when SSE sends it again. One that expired is still recognized by its emoji when it is pushed back.
    private static readonly TimeSpan PendingTtl = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, PendingSend> _pending = new();
    // @person, #channel → name (replaced before sending to Teams); shared by sending and by comparing what is pushed
    // back.
    private readonly ConcurrentDictionary<string, string> _userNames = new();
    private readonly ConcurrentDictionary<string, string> _channelNames = new();
    private bool _customSentEmojiUnknown;

    /// <summary>
    /// Whether sending is on (<c>Relay:Slack:AppToken</c> is set). When it is off, there is no need to look for emoji
    /// on Slack for what is pushed back.
    /// </summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(options.Value.Slack.AppToken);

    /// <summary>The bot's own user id; null when it cannot be found (see <see cref="SlackBotIdentity"/>).</summary>
    public async Task<string?> BotUserIdAsync(CancellationToken ct) => (await bot.GetAsync(ct))?.UserId;

    /// <summary>
    /// Slack ts → clientMessageId: without the decimal point (<c>1729834567.123456</c> → <c>1729834567123456</c>).
    /// </summary>
    public static string ClientMessageId(string ts) => ts.Replace(".", "", StringComparison.Ordinal);

    /// <summary>
    /// clientMessageId → the ts of the Slack message it may be; null when it does not look like one. The ids Teams' own
    /// clients make have 16 digits too, so the length cannot tell them apart.
    /// Hence the time it gives has to be within <see cref="MaxSendDelay"/> before the Teams message, which a random
    /// number hardly ever is. It only works on the string, without floating point.
    /// </summary>
    public static string? TsFromClientMessageId(string? clientMessageId, DateTimeOffset messageTime)
    {
        if (clientMessageId is not { Length: 16 } || !clientMessageId.All(char.IsAsciiDigit))
            return null;
        var sentAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(clientMessageId[..10], CultureInfo.InvariantCulture));
        if (sentAt > messageTime + ClockSkew || sentAt < messageTime - MaxSendDelay)
            return null;
        return $"{clientMessageId[..10]}.{clientMessageId[10..]}";
    }

    /// <summary>
    /// The earliest time a message sent from this Slack message can appear in Teams: the ts from its clientMessageId
    /// minus the clock skew.
    /// When looking for it in the chat, paging can stop once it is earlier than this. Null when it cannot be read (not
    /// 16 digits).
    /// </summary>
    internal static DateTimeOffset? EarliestSend(string clientMessageId) =>
        clientMessageId is { Length: 16 } && clientMessageId.All(char.IsAsciiDigit)
            ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(clientMessageId[..10], CultureInfo.InvariantCulture)) - ClockSkew
            : null;

    /// <summary>Registers before sending; <see cref="MatchAsync"/> finds it when it is pushed back.</summary>
    public PendingSend Register(string clientMessageId, string channel, string ts, bool inThread)
    {
        var cutoff = DateTimeOffset.UtcNow - PendingTtl;
        foreach (var (id, old) in _pending)
            if (old.RegisteredAt < cutoff)
                _pending.TryRemove(id, out _);
        return _pending[clientMessageId] = new PendingSend(channel, ts, inThread, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// What this Slack message looks like when sent to Teams (HTML): the @bot at the start is removed, and @person /
    /// #channel become names (kept once looked up).
    /// </summary>
    internal async Task<string> ToHtmlAsync(HistoryMessage message, string botUserId, CancellationToken ct)
    {
        var (users, channels) = SlackRichText.References(message.Text, message.Blocks);
        foreach (var user in users.Where(u => !_userNames.ContainsKey(u)))
            if (await slack.GetUserNameAsync(user, ct) is { } name)
                _userNames[user] = name;
        foreach (var channel in channels.Where(c => !_channelNames.ContainsKey(c)))
            if (await slack.GetChannelNameAsync(channel, ct) is { } name)
                _channelNames[channel] = name;
        return SlackRichText.ToHtml(message.Text, message.Blocks, botUserId, _userNames.GetValueOrDefault, _channelNames.GetValueOrDefault);
    }

    /// <summary>The one registered in memory (without asking Slack); null when there is none.</summary>
    public PendingSend? Pending(string? clientMessageId) =>
        clientMessageId is not null && _pending.TryGetValue(clientMessageId, out var send) ? send : null;

    /// <summary>
    /// Whether what Teams pushed back was sent from Slack. Memory first; when it is not there (the relay was
    /// restarted), the clientMessageId is turned back into a ts, and the message in <paramref name="channel"/> is
    /// checked for the bot's status emoji (it may still be ⏳ after a restart; one with ⚠️ was delivered after all).
    /// Null when it was not.
    /// </summary>
    public async Task<PendingSend?> MatchAsync(MessageDto message, string channel, CancellationToken ct)
    {
        if (message.ClientMessageId is not { } id)
            return null;
        if (_pending.TryGetValue(id, out var pending))
            return pending;
        if (!Enabled || TsFromClientMessageId(id, message.Time) is not { } ts)
            return null;
        if (await slack.GetReactionsAsync(channel, ts, ct) is not { } sent
            || await BotUserIdAsync(ct) is not { } bot
            || !HasStatus(sent, bot, includeFailed: true))
            return null;
        var inThread = sent.ThreadTs is { } threadTs && threadTs != ts;
        return _pending[id] = new PendingSend(channel, ts, inThread, DateTimeOffset.UtcNow);
    }

    /// <summary>Whether the message has a status emoji from the bot: ⏳ or sent, and ⚠️ too when asked for.</summary>
    internal bool HasStatus(HistoryMessage message, string botUserId, bool includeFailed) =>
        IsSent(message, botUserId) || IsSending(message, botUserId) || (includeFailed && IsFailed(message, botUserId));

    /// <summary>
    /// The bot added the sent emoji (both the one in the settings and the default count, so what was sent before a
    /// change of the settings is still recognized).
    /// </summary>
    internal bool IsSent(HistoryMessage message, string botUserId) =>
        ByBot(message, botUserId, DefaultSentEmoji) || ByBot(message, botUserId, options.Value.Slack.SentEmoji);

    internal bool IsStatusEmoji(string name) =>
        name is SendingEmoji or FailedEmoji
        || name == DefaultSentEmoji
        || name == options.Value.Slack.SentEmoji;

    /// <summary>
    /// Still ⏳: it is being sent, or the relay restarted / Slack failed halfway last time, and nobody knows whether it
    /// was sent.
    /// </summary>
    internal static bool IsSending(HistoryMessage message, string botUserId) => ByBot(message, botUserId, SendingEmoji);

    /// <summary>
    /// Marked ⚠️ last time: either it was certain that it was not sent, or the result was unclear and the chat did not
    /// have it yet (it may appear later).
    /// </summary>
    internal static bool IsFailed(HistoryMessage message, string botUserId) => ByBot(message, botUserId, FailedEmoji);

    private static bool ByBot(HistoryMessage message, string botUserId, string emoji) =>
        message.Reactions?.Any(r => r.Name == emoji && r.Users?.Contains(botUserId) == true) == true;


    public async Task MarkSendingAsync(string channel, string ts, CancellationToken ct)
    {
        await ReactStatusAsync(channel, ts, SendingEmoji, add: true, ct);
        await ReactStatusAsync(channel, ts, FailedEmoji, add: false, ct); // the ⚠️ of the last time, on a Retry
    }

    internal async Task<bool> TryMarkFailedAsync(PendingSend send, string clientMessageId, CancellationToken ct)
    {
        await send.CompletionGate.WaitAsync(ct);
        try
        {
            if (send.Confirmed || send.Delivered)
                return false;
            await ReactStatusAsync(send.Channel, send.Ts, FailedEmoji, add: true, ct);
            await ReactStatusAsync(send.Channel, send.Ts, SendingEmoji, add: false, ct);
            _pending.TryRemove(clientMessageId, out _);
            return true;
        }
        finally
        {
            send.CompletionGate.Release();
        }
    }

    /// <summary>
    /// Teams took it (the API returned an id, or it was pushed back): the status becomes sent, and one posted at the
    /// top level is recorded in <see cref="MessageLinks"/> (so that quotes and reactions in Teams connect to it). Both
    /// sending and the push call this, and calling it twice does no harm.
    /// </summary>
    public async Task ConfirmAsync(PendingSend send, string? teamsId, string? chat, CancellationToken ct)
    {
        // Remember first that it was delivered: if switching the emoji fails below, the sending side will not mark it
        // as failed and say it can be sent again, even when its query finds nothing.
        send.MarkDelivered();
        // Record the link first, confirmed or not: the side that confirms first (the API response) may have no Teams
        // id, and only the push can fill it in.
        // The version is null: whether it is edited later goes by the Edited / Deleted marks, without assuming that
        // "version = id".
        if (!send.InThread && teamsId is not null && links.Lookup(teamsId) is null)
            links.Remember(teamsId, send.Channel, send.Ts, "", null, chat: chat, byBot: false);
        await send.CompletionGate.WaitAsync(ct);
        try
        {
            if (send.Confirmed)
                return;
            await AddSentEmojiAsync(send.Channel, send.Ts, ct);
            await ReactStatusAsync(send.Channel, send.Ts, SendingEmoji, add: false, ct);
            await ReactStatusAsync(send.Channel, send.Ts, FailedEmoji, add: false, ct);
            send.SetConfirmed();
        }
        finally
        {
            send.CompletionGate.Release();
        }
    }

    // 📤 is a fixed mark, always added first: both preventing duplicates and recognizing it after a restart rely on it.
    private async Task AddSentEmojiAsync(string channel, string ts, CancellationToken ct)
    {
        await ReactStatusAsync(channel, ts, DefaultSentEmoji, add: true, ct);
        var name = options.Value.Slack.SentEmoji;
        if (name == DefaultSentEmoji || _customSentEmojiUnknown)
            return;
        try
        {
            if (await slack.ReactAsync(channel, ts, name, add: true, ct))
                return;
            logger.LogWarning("Slack doesn't know the emoji :{Emoji}: (Relay:Slack:SentEmoji); only :{Default}: is added", name, DefaultSentEmoji);
            _customSentEmojiUnknown = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Adding the display emoji :{Emoji}: failed; :{Default}: is there", name, DefaultSentEmoji);
        }
    }

    private async Task ReactStatusAsync(string channel, string ts, string name, bool add, CancellationToken ct)
    {
        if (!await slack.ReactAsync(channel, ts, name, add, ct))
            throw new InvalidOperationException($"Slack doesn't know the send-status emoji :{name}:");
    }
}

/// <summary>
/// A message sent from Slack: in which channel, which one, and whether it is a reply in a thread.
/// <c>Delivered</c> = Teams took it; <c>Confirmed</c> = and the sent emoji is in place.
/// </summary>
public sealed record PendingSend(string Channel, string Ts, bool InThread, DateTimeOffset RegisteredAt)
{
    private int _confirmed;
    private int _delivered;

    // Delivered (a push or the API response) and failed (an API failure, or not found) may end at the same time: only
    // one side at a time may switch a message's status, and the later one stops when it sees that it is confirmed, so a
    // delivered message is never marked as failed.
    internal SemaphoreSlim CompletionGate { get; } = new(1, 1);

    public bool Confirmed => Volatile.Read(ref _confirmed) != 0;

    /// <summary>
    /// It is known that Teams took it (the API response or a push); the emoji may not be switched yet.
    /// </summary>
    public bool Delivered => Volatile.Read(ref _delivered) != 0;

    internal void SetConfirmed() => Volatile.Write(ref _confirmed, 1);

    internal void MarkDelivered() => Volatile.Write(ref _delivered, 1);
}
