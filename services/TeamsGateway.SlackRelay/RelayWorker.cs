using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using Polly;
using TeamsGateway.Contracts;
using TeamsGateway.SlackRelay.Formatting;
using TeamsGateway.SlackRelay.Gateway;
using TeamsGateway.SlackRelay.Slack;

namespace TeamsGateway.SlackRelay;

/// <summary>
/// Teams → Slack：從 <see cref="IEventSource"/> 逐筆收 gateway 的事件，把 Teams 訊息轉貼進對應 Slack 頻道。
/// 游標、續接、重連都在 source 裡（ADR 0006）；這裡處理完一筆才拿下一筆。
/// </summary>
public sealed class RelayWorker(
    IEventSource source,
    SlackClient slack,
    GatewayMediaClient media,
    MessageLinks links,
    SendTracker sends,
    SlackBotIdentity bot,
    TeamsAccount account,
    IOptions<RelayOptions> options,
    ILogger<RelayWorker> logger) : BackgroundService
{
    private const int MaxImagesPerMessage = 10;

    // Teams 圖片網址 → 已上傳的 Slack file id：編輯時同一張圖不重傳（訊息是逐則處理，不用 concurrent）。
    // 滿了就整個清掉：代價只是很舊的訊息被編輯時圖再傳一次，換來常駐時記憶體不會一直長
    private readonly Dictionary<string, string> _uploadedImages = new();
    private const int MaxUploadedImages = 2000;

    // Teams 帳號（MRI）→ 最近看到的顯示名稱。引用 HTML 裡的作者名不可靠（可能是舊名或 "Display Name"），
    // Teams 自己也是拿 MRI 查名字。純記憶體：重啟後要等那個人講過話才查得到，查不到就退回 HTML 裡的名字
    private readonly Dictionary<string, string> _senderNames = new();
    private const int MaxSenderNames = 5000;

    // Slack thread（channel/ts）→ 裡面已經貼過的表情留言的事件序號。relay 重啟後從 afterMessage 續接會重送表情事件，
    // 表情沒有版本號，靠序號認出貼過的。第一次碰到某個 thread 才去 Slack 讀；滿了整個清掉，代價只是再讀一次
    private readonly Dictionary<string, HashSet<long>> _reactionNotes = new();
    private const int MaxReactionThreads = 2000;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var opts = options.Value;
        var routes = BuildRoutes(opts.Slack.Routes, logger);
        if (!HasDestination(opts.Slack, routes))
        {
            logger.LogError("Relay:Slack:BotToken or a channel is not configured; the relay is not starting");
            return;
        }

        // 有路由就只訂閱那些對話；否則訂全部（走 DefaultChannel）
        IReadOnlyCollection<string>? chats = routes.Count > 0 ? routes.Keys : null;
        logger.LogInformation("Relay starting: {Count} routes, default={Default}", routes.Count, opts.Slack.DefaultChannel ?? "(none)");

        // 從 Slack 歷史回補近期的訊息對應（metadata 夾著 Teams id），重啟後才連得回舊訊息的回覆 / 編輯
        await WarmupLinksAsync(routes, opts.Slack.DefaultChannel, opts.Links.RetentionHours, ct);

        // 單則的失敗在 WithRetryAsync 裡處理（等 Slack 恢復，或放棄那則），不會冒出來中斷串流
        await foreach (var evt in source.ReadAsync(chats, ct))
        {
            var task = evt.Payload switch
            {
                MessageDto message => RelayWithRetryAsync(message, routes, opts.Slack.DefaultChannel, ct),
                ReactionDto reaction => RelayReactionWithRetryAsync(reaction, Seq(evt.Id), ct),
            };
            await task;
        }
    }

    /// <summary>worker 要不要啟動、<c>/health</c> 算不算在轉送，用同一個條件。</summary>
    internal static bool HasDestination(RelayOptions.SlackSettings slack, Dictionary<string, string> routes) =>
        !string.IsNullOrWhiteSpace(slack.BotToken) && (slack.DefaultChannel is not null || routes.Count > 0);

    /// <summary>
    /// Routes → 對照表。同一個 Teams 對話設了兩次以後面為準並警告（用 ToDictionary 會丟例外、整個 relay 起不來），
    /// 缺 chat / channel 的略過。
    /// </summary>
    internal static Dictionary<string, string> BuildRoutes(IEnumerable<RelayOptions.ChannelRoute> routes, ILogger logger)
    {
        var map = new Dictionary<string, string>();
        foreach (var route in routes)
        {
            if (string.IsNullOrWhiteSpace(route.Chat) || string.IsNullOrWhiteSpace(route.Channel))
            {
                logger.LogWarning("Skipping an incomplete route: chat={Chat} channel={Channel}", route.Chat, route.Channel);
                continue;
            }
            if (map.TryGetValue(route.Chat, out var existing) && existing != route.Channel)
                logger.LogWarning("Duplicate route: {Chat} is set to both {First} and {Second}; using the latter", route.Chat, existing, route.Channel);
            map[route.Chat] = route.Channel;
        }
        return map;
    }

    /// <summary>單則轉送失敗後的重試間隔。Slack 連不上時用完了接著加倍等（見 <see cref="OutageMaxDelay"/>），其他錯誤用完就放棄這則。</summary>
    internal TimeSpan[] RetryDelays { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    /// <summary>Slack 限流卻沒說要等多久時等這麼久。</summary>
    internal TimeSpan RateLimitFallback { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Slack 連不上時，兩次重試最多隔這麼久。</summary>
    internal TimeSpan OutageMaxDelay { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Slack 有回應、但一直說自己出錯（<c>internal_error</c> 之類）時最多試這麼久，從第一次出錯算起。跟連不上不同：可能是這一則的內容讓它出錯，
    /// 一直等下去會把後面所有對話的訊息都卡住。
    /// </summary>
    internal TimeSpan SlackErrorPatience { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 轉一則。Slack 不通時等到恢復，不放棄：放棄的那則重啟續接也補不回來（續接點是 Slack 上最新那則），而事件在 gateway
    /// 留好幾天，等得起。後面的事件跟著排隊。
    /// <list type="bullet">
    /// <item>限流：照 Retry-After 等到能送（睡眠醒來補的一批訊息很容易撞到每頻道約每秒一則的上限）。</item>
    /// <item>連不上、逾時、5xx：退避重試，不限次數。</item>
    /// <item>Slack 回 <c>internal_error</c> 之類：最多連續試 <see cref="SlackErrorPatience"/>；前面斷線等掉的時間不算。</item>
    /// <item>其他（程式錯誤、看不懂的回應）：重試也不會好，試完 <see cref="RetryDelays"/> 就記 error 放棄這則。</item>
    /// </list>
    /// </summary>
    internal Task RelayWithRetryAsync(MessageDto message, Dictionary<string, string> routes, string? defaultChannel, CancellationToken ct) =>
        WithRetryAsync($"message {message.Id} ({message.ConversationId})", attempt => RelayAsync(message, routes, defaultChannel, attempt, ct), ct);

    internal Task RelayReactionWithRetryAsync(ReactionDto reaction, long? seq, CancellationToken ct) =>
        WithRetryAsync($"reaction {reaction.Emoji} (message {reaction.MessageId})", attempt => RelayReactionAsync(reaction, seq, ct, attempt), ct);

    private async Task WithRetryAsync(string what, Func<RelayAttempt, Task> relay, CancellationToken ct)
    {
        var attempt = new RelayAttempt();
        var outages = 0;
        var reported = 0;
        var reportedSince = 0L;
        var failures = 0;
        while (true)
        {
            TimeSpan delay;
            try
            {
                await relay(attempt);
                return;
            }
            catch (SlackTransientException ex) when (ex.RateLimited && !ct.IsCancellationRequested)
            {
                delay = ex.RetryAfter ?? RateLimitFallback;
                logger.LogWarning("Slack rate limited while relaying {What}; retrying in {Delay}", what, delay);
            }
            catch (SlackTransientException ex) when (ex.Reported && !ct.IsCancellationRequested
                                                     && (reported < RetryDelays.Length || Stopwatch.GetElapsedTime(reportedSince) < SlackErrorPatience))
            {
                attempt.MaybePosted = true;
                if (reported == 0)
                    reportedSince = Stopwatch.GetTimestamp();
                delay = OutageDelay(reported++);
                logger.LogWarning(ex, "Slack failed while relaying {What} (attempt {Attempt}); retrying in {Delay}", what, reported, delay);
            }
            catch (Exception ex) when (IsOutage(ex) && !ct.IsCancellationRequested)
            {
                attempt.MaybePosted = true; // 逾時、回應斷掉時可能其實貼成了
                reported = 0; // 整個不通，就不是這一則的內容造成的：恢復後重新算
                delay = OutageDelay(outages++);
                logger.LogWarning(ex, "Slack is unavailable while relaying {What} (attempt {Attempt}); retrying in {Delay}", what, outages, delay);
            }
            catch (Exception ex) when (ex is not SlackTransientException && !ct.IsCancellationRequested && failures < RetryDelays.Length)
            {
                attempt.MaybePosted = true;
                delay = RetryDelays[failures++];
                logger.LogWarning(ex, "Relaying {What} failed; retrying in {Delay}", what, delay);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Relaying {What} still failed after {Attempts} retries; giving up", what, failures + reported + outages);
                return;
            }
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>
    /// 不是這一則的問題、等一下就會好：連不上（<see cref="HttpRequestException"/>、讀到一半斷線）、逾時、
    /// resilience 擋下的（逾時、斷路器打開）、5xx。Slack 有回應但說自己出錯的不算（<see cref="SlackTransientException.Reported"/>）。
    /// </summary>
    private static bool IsOutage(Exception ex) =>
        ex is HttpRequestException or IOException or OperationCanceledException or ExecutionRejectedException or SlackTransientException { Reported: false };

    /// <summary>第 <paramref name="failures"/> 次（從 0 起）失敗後等多久：先照 <see cref="RetryDelays"/>，用完從最後一個加倍，到 <see cref="OutageMaxDelay"/> 為止。</summary>
    internal TimeSpan OutageDelay(int failures)
    {
        if (failures < RetryDelays.Length)
            return RetryDelays[failures];
        var delay = RetryDelays.LastOrDefault(TimeSpan.FromSeconds(1)) * Math.Pow(2, Math.Min(failures - RetryDelays.Length + 1, 16));
        return delay < OutageMaxDelay ? delay : OutageMaxDelay;
    }

    /// <summary>同一筆事件重試之間要記得的事：重試不限次數，已經做過的不能每次都再做一遍。</summary>
    internal sealed class RelayAttempt
    {
        /// <summary>第一次試的時間：重試時找「其實貼成了」的那則，從這時開始找就夠。</summary>
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

        /// <summary>上一次失敗時可能其實已經貼成了（逾時、回應斷掉）：再貼之前先看頻道裡有沒有。</summary>
        public bool MaybePosted { get; set; }

        /// <summary>編輯時舊版已經進 thread 留證：原地更新一直失敗時不要每次重試都再留一則。</summary>
        public bool Archived { get; set; }
    }

    /// <summary>
    /// 有人在 Teams 按 / 收回表情：在那則 Slack 訊息的 thread 留一句「*誰* reacted 👀」/「removed」，
    /// bot 也在原訊息按上同一個 Slack 表情（頻道裡就看得到有人按），最後一個人收回時拿掉。
    /// 那則沒轉過（或太舊、對應已清掉）就沒地方掛，略過。
    /// <paramref name="seq"/> 是 gateway 的事件序號：thread 裡已經有同一個序號的留言（relay 重啟後續接重送的）就不再貼；
    /// 原生表情的按 / 收回本來就冪等，照做。
    /// </summary>
    internal async Task RelayReactionAsync(ReactionDto reaction, long? seq, CancellationToken ct, RelayAttempt? attempt = null)
    {
        if (reaction.UserName is { } known)
            RememberSender(reaction.UserMri, known);
        if (links.Lookup(reaction.MessageId) is not { } target)
            return;

        if (attempt?.MaybePosted == true)
            _reactionNotes.Remove(ThreadKey(target.Channel, target.Ts)); // 留言可能貼成了：重讀 thread 才知道
        var notes = seq is null ? null : await ReactionNotesAsync(target.Channel, target.Ts, ct);
        if (notes is null || !notes.Contains(seq.GetValueOrDefault()))
        {
            var who = reaction.UserName ?? SenderName(reaction.UserMri) ?? "Someone";
            var verb = reaction.Added ? "reacted" : "removed";
            // 貼成了才記：沒貼成的下次重送還會再試
            if (await slack.PostReactionNoteAsync(target.Channel, target.Ts,
                    $"*{TeamsText.EscapeMrkdwn(who)}* {verb} {TeamsText.EscapeMrkdwn(TeamsEmoji.Glyph(reaction.Emoji))}", seq, ct))
                notes?.Add(seq.GetValueOrDefault());
        }

        // 不同 Teams 表情可能對到同一個 Slack 表情（like / yes 都是 👍）：其中一個收回到 0 就會拿掉，可以接受
        if (TeamsEmoji.SlackName(reaction.Emoji) is { } name && (reaction.Added || reaction.Count == 0)
            && (target.ByBot || !sends.IsStatusEmoji(name)))
        {
            try
            {
                await slack.ReactAsync(target.Channel, target.Ts, name, add: reaction.Added, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Mirroring Teams reaction {Emoji} to Slack failed", reaction.Emoji);
            }
        }
    }

    private async Task RelayAsync(MessageDto message, Dictionary<string, string> routes, string? defaultChannel, RelayAttempt attempt, CancellationToken ct)
    {
        RememberSender(message); // 先記：回覆引用自己的訊息時，這一則就查得到
        var channel = routes.GetValueOrDefault(message.ConversationId) ?? defaultChannel;
        if (channel is null)
            return; // 沒對應頻道、也沒 default

        var version = message.Version;

        // 這則我們轉過 → 編輯 / 刪除：原地更新，舊版進 thread 留證（不加 (edited)，靠 Slack 原生標記）
        if (links.Lookup(message.Id) is { } prior)
        {
            if (!IsNewer(message, prior.Version))
            {
                // 重送（斷線補收等），Slack 上已經是這一版：不要再留證一次。
                if (!prior.ByBot && sends.Pending(message.ClientMessageId) is { Confirmed: false } unconfirmed)
                    await TryConfirmAsync(unconfirmed, message, ct);
                return;
            }
            if (!prior.ByBot)
            {
                await RelayHumanSendEditAsync(message, prior, version, attempt, ct);
                return;
            }
            // bot 轉的那則一定記了版本（新貼的帶 message.Version，重啟回補只認帶版本的 metadata）
            var shown = prior.Version!.Value;
            if (!attempt.Archived && attempt.MaybePosted
                && await slack.ReadArchivedVersionAsync(prior.Channel, prior.Ts, message.Id, (await bot.RequireAsync(ct)).BotId, ct) >= shown)
                attempt.Archived = true;
            if (!attempt.Archived)
                await slack.PostArchiveAsync(prior.Channel, prior.Ts, $"{VersionLabel(message.Id, shown)}\n{prior.Text}", prior.Images, message.Id, shown, ct);
            attempt.Archived = true;
            var updated = message.Deleted
                ? new SlackContent("_(message deleted)_", []) // 誰說的、原本寫什麼，在上面那則 thread 留證裡
                : await FormatAsync(message, prior.Channel, ct);
            if (await slack.UpdateMessageAsync(prior.Channel, prior.Ts, updated.Text, message.Id, version, updated.Images, ct, message.ConversationId,
                    await account.IsSelfAsync(message.From, ct)))
                links.Remember(message.Id, prior.Channel, prior.Ts, updated.Text, version, updated.Images, message.ConversationId);
            return;
        }

        // 從 Slack 發過去的（ADR 0012）：頂層發的那則就代表 Teams 上的這句，不再貼；thread 裡發的照一般訊息貼到頂層
        if (await sends.MatchAsync(message, channel, ct) is { } sent)
        {
            if (!sent.InThread)
            {
                await sends.ConfirmAsync(sent, message.Id, message.ConversationId, ct);
                // 重啟後第一個收到的可能是 Teams 上的編輯 / 刪除，不是原本那則
                if (links.Lookup(message.Id) is { ByBot: false } recovered && IsNewer(message, recovered.Version))
                    await RelayHumanSendEditAsync(message, recovered, version, attempt, ct);
                return;
            }
            await TryConfirmAsync(sent, message, ct);
        }

        if (string.IsNullOrEmpty(message.Content) && message.Attachments is not { Count: > 0 })
            return; // 新訊息但無文字也無附件（純系統事件），不轉

        if (attempt.MaybePosted && await FindPostedAsync(channel, message.Id, attempt.StartedAt, ct) is { } posted)
        {
            links.Remember(message.Id, channel, posted.Ts, posted.Text, posted.Version, chat: posted.Chat);
            return;
        }

        var content = await FormatAsync(message, channel, ct);
        var ts = await slack.PostMessageAsync(channel, content.Text, message.Id, version, content.Images, ct, message.ConversationId,
            await account.IsSelfAsync(message.From, ct));
        if (ts is not null)
            links.Remember(message.Id, channel, ts, content.Text, version, content.Images, message.ConversationId); // 記住對應，給之後的回覆 / 編輯用
    }

    /// <summary>前幾次其實貼成了的那則：頻道裡 <paramref name="since"/> 之後、metadata 是這個 Teams id 的；沒有回 null。</summary>
    private async Task<SlackClient.RelayedMessage?> FindPostedAsync(string channel, string teamsId, DateTimeOffset since, CancellationToken ct)
    {
        var oldest = (since - SendTracker.ClockSkew).ToUnixTimeSeconds();
        foreach (var relayed in await slack.ReadRelayedAsync(channel, oldest, (await bot.RequireAsync(ct)).BotId, ct, throwIfTransient: true))
            if (relayed.TeamsId == teamsId)
                return relayed;
        return null;
    }

    /// <summary>
    /// 推回來時換成已送出表情，失敗只記 warning、不卡住後面的事件：送到的事已經記在記憶體（發話那邊不會再把它標成失敗），
    /// 表情沒換成的話之後按 Send 也會先查到它已經送過。被限流就讓整筆等一下重來。
    /// </summary>
    private async Task TryConfirmAsync(PendingSend send, MessageDto message, CancellationToken ct)
    {
        try
        {
            await sends.ConfirmAsync(send, message.Id, message.ConversationId, ct);
        }
        catch (Exception ex) when (ex is not SlackTransientException { RateLimited: true } && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Marking Slack message {Channel}/{Ts} as sent failed", send.Channel, send.Ts);
        }
    }

    /// <summary>
    /// 人在 Slack 頂層發、送到 Teams 的那則（ADR 0012）在 Teams 上被改了：bot 改不了人發的訊息，新版貼在它的 thread。
    /// 對應表沒記版本（剛送出、或重啟後從表情補回來的）、或上次試的時候可能貼成了，先看 thread 裡貼過哪一版：
    /// 重啟後 gateway 會重送之前的編輯，不要每次重啟都再貼。
    /// Slack 上本來就是這個樣子（從 Slack 同步過去的，ADR 0013）也不貼。貼成了才記版本，沒貼成的下次重送還會再試。
    /// </summary>
    private async Task RelayHumanSendEditAsync(MessageDto message, MessageLinks.SlackRef prior, long version, RelayAttempt attempt, CancellationToken ct)
    {
        var chat = prior.Chat ?? message.ConversationId;
        if ((prior.Version is null || attempt.MaybePosted)
            && await slack.ReadEditNoteVersionAsync(prior.Channel, prior.Ts, message.Id, (await bot.RequireAsync(ct)).BotId, ct) is { } noted && noted >= version)
        {
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, noted, prior.Images, chat, byBot: false);
            return;
        }
        if (await SlackAlreadyShowsAsync(message, prior, ct))
        {
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, version, prior.Images, chat, byBot: false);
            return;
        }
        var changed = message.Deleted ? new SlackContent("", []) : await FormatAsync(message, prior.Channel, ct);
        if (await slack.PostEditNoteAsync(prior.Channel, prior.Ts,
                message.Deleted ? "_Deleted in Teams_" : $"_Edited in Teams_\n{changed.Text}", changed.Images, message.Id, version, ct))
            links.Remember(message.Id, prior.Channel, prior.Ts, prior.Text, version, prior.Images, chat, byBot: false);
    }

    /// <summary>
    /// Slack 上那則已經是 Teams 推回來的這個樣子，不用貼 note：刪除時 Slack 上也刪了；編輯時轉成送出用的 HTML 後文字一樣。
    /// 從 Slack 同步過去的編輯 / 刪除（ADR 0013）推回來就是這樣，relay 重啟後重送也認得出來（不靠記憶體）。
    /// Slack 上刪了、Teams 上只是改了也不貼：刪掉的訊息底下沒地方貼，那是本人刪的。
    /// </summary>
    private async Task<bool> SlackAlreadyShowsAsync(MessageDto message, MessageLinks.SlackRef prior, CancellationToken ct)
    {
        var current = await slack.GetMessageAsync(prior.Channel, prior.Ts, null, ct);
        if (current is null or { Subtype: "tombstone" })
            return true;
        return !message.Deleted
               && SlackRichText.SameText(await sends.ToHtmlAsync(current, (await bot.RequireAsync(ct)).UserId, ct), message.Content);
    }

    /// <summary>
    /// 轉過的訊息又來一次時，是真的有新版（編輯 / 刪除）還是重送。
    /// 對應表沒記版本（從 Slack 發過去、還沒看過 Teams 推回來的版本，見 <see cref="SendTracker"/>）時，只有帶編輯 / 刪除標記才當新版。
    /// </summary>
    public static bool IsNewer(MessageDto message, long? shownVersion) =>
        shownVersion is { } shown ? message.Version > shown : message.Edited || message.Deleted;

    /// <summary>
    /// thread 留證的標題：那一版是原文還是編輯、什麼時候寫的。連續編輯時一眼看出新舊。
    /// 時間用 Slack 的 <c>&lt;!date&gt;</c>，依看的人的時區顯示、精確到秒（同一分鐘內連改也分得出）。
    /// </summary>
    public static string VersionLabel(string messageId, long version)
    {
        var kind = version.ToString(CultureInfo.InvariantCulture) == messageId ? "Original" : "Edited";
        var fallback = DateTimeOffset.FromUnixTimeMilliseconds(version).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return $"_{kind}_ · <!date^{version / 1000}^{{date_short_pretty}} {{time_secs}}|{fallback}>";
    }

    /// <summary>加入各頻道並讀近 <paramref name="retentionHours"/> 的歷史，從 metadata 把 Teams id → Slack 訊息 撈回對應表。</summary>
    internal async Task WarmupLinksAsync(Dictionary<string, string> routes, string? defaultChannel, int retentionHours, CancellationToken ct)
    {
        var channels = new HashSet<string>(routes.Values);
        if (!string.IsNullOrWhiteSpace(defaultChannel))
            channels.Add(defaultChannel);
        if (channels.Count == 0)
            return;

        var oldest = DateTimeOffset.UtcNow.AddHours(-retentionHours).ToUnixTimeSeconds();
        var botId = await BotIdForWarmupAsync(ct);
        foreach (var channel in channels)
        {
            try
            {
                await slack.JoinChannelAsync(channel, ct); // 要是成員才讀得到歷史
                var recent = await slack.ReadRelayedAsync(channel, oldest, botId, ct);
                foreach (var m in recent)
                    links.Remember(m.TeamsId, channel, m.Ts, m.Text, m.Version, chat: m.Chat);
                // 近期沒轉過東西：往更早找最新一則當續接點，不然重啟後從「現在」開始，停機期間 gateway 發出的事件就漏了
                if (recent.Count == 0 && await slack.ReadNewestRelayedAsync(channel, botId, ct) is { } newest)
                    links.Remember(newest.TeamsId, channel, newest.Ts, newest.Text, newest.Version, chat: newest.Chat);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Loading message links from {Channel} failed (the app may lack the channels:history / channels:join scopes)", channel);
            }
        }
        logger.LogInformation("Loaded {Count} message links from Slack (last {Hours}h)", links.Count, retentionHours);
    }

    /// <summary>回補前要先知道自己是哪個 bot：一時查不到就退避重試。</summary>
    private async Task<string?> BotIdForWarmupAsync(CancellationToken ct)
    {
        for (var delay = RetryDelays.FirstOrDefault(TimeSpan.FromSeconds(1)); ; delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, RateLimitFallback.Ticks)))
        {
            try
            {
                return (await bot.RequireAsync(ct)).BotId;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Slack auth.test failed; retrying in {Delay} before warmup", delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private static string Header(MessageDto message) => $"{Name(message)}:";

    private static string Name(MessageDto message) =>
        $"*{TeamsText.EscapeMrkdwn(string.IsNullOrWhiteSpace(message.FromName) ? message.From ?? "unknown" : message.FromName)}*";

    private void RememberSender(MessageDto message)
    {
        if (message.From is { Length: > 0 } mri && !string.IsNullOrWhiteSpace(message.FromName))
            RememberSender(mri, message.FromName);
    }

    private void RememberSender(string mri, string name)
    {
        if (_senderNames.Count >= MaxSenderNames && !_senderNames.ContainsKey(mri))
            _senderNames.Clear(); // 滿了整個清掉：常駐很久也不會一直長，代價只是暫時退回 HTML 裡的名字
        _senderNames[mri] = name;
    }

    private string? SenderName(string mri) => _senderNames.GetValueOrDefault(mri);

    private static string ThreadKey(string channel, string ts) => $"{channel}/{ts}";

    /// <summary>某則 Slack 訊息 thread 裡已經貼過的表情留言序號；第一次碰到這個 thread 才去 Slack 讀，之後用記憶體裡的。</summary>
    private async Task<HashSet<long>> ReactionNotesAsync(string channel, string ts, CancellationToken ct)
    {
        var key = ThreadKey(channel, ts);
        if (_reactionNotes.TryGetValue(key, out var notes))
            return notes;
        if (_reactionNotes.Count >= MaxReactionThreads)
            _reactionNotes.Clear();
        notes = [.. await slack.ReadReactionSeqsAsync(channel, ts, (await bot.RequireAsync(ct)).BotId, ct)];
        _reactionNotes[key] = notes;
        return notes;
    }

    /// <summary>SSE 的 <c>id</c>（gateway 事件序號）；沒有或看不懂就 null，表情留言就不去重。</summary>
    private static long? Seq(string? eventId) =>
        long.TryParse(eventId, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : null;

    /// <summary>發話者那行 + 內文：內文一律另起一行（單行、多行、回覆看起來都一致）；沒內文（只有圖 / 附件）就只有發話者。</summary>
    internal static string Compose(string header, string body) => body.Length > 0 ? $"{header}\n{body}" : header;

    private async Task<SlackContent> FormatAsync(MessageDto message, string channel, CancellationToken ct)
    {
        // 回覆：被引用的每一則若我們轉過，就在第一行接一個指向它的 permalink（Slack 會 unfurl 成原生引用）、不再畫 blockquote；
        // 沒轉過的照樣畫成 blockquote。連結用作者名當標籤，不貼裸網址
        var replyLinks = new List<string>();
        var linkedQuotes = new HashSet<string>();
        foreach (var quote in TeamsText.Quotes(message.Content))
        {
            if (links.Lookup(quote.Id) is { } slackRef
                && await slack.GetPermalinkAsync(slackRef.Channel, slackRef.Ts, ct) is { } permalink)
            {
                var author = (quote.AuthorMri is { } mri ? SenderName(mri) : null) ?? quote.Author ?? "message";
                replyLinks.Add($"<{permalink}|{TeamsText.EscapeMrkdwn(author)}>");
                linkedQuotes.Add(quote.Id);
            }
        }

        var body = TeamsText.ToSlack(message.Content, linkedQuotes, SenderName);
        // 回覆的第一行讀起來是一句話：「*Bob* replied to Alice, Carol」（不加冒號），內容在下一行
        var header = replyLinks.Count == 0 ? Header(message) : $"{Name(message)} replied to {string.Join(", ", replyLinks)}";

        var text = Compose(header, body).TrimEnd();

        // 圖片（內嵌的 + 附件裡的）貼成 image block；其他附件列成連結
        var attachments = message.Attachments ?? [];
        var imageAttachments = attachments.Where(TeamsText.IsImage).ToList();
        var imageUrls = TeamsText.ImageUrls(message.Content)
            .Concat(imageAttachments.Select(a => TeamsText.ImageUrl(a)!))
            .Distinct()
            .ToList();
        var files = attachments.Where(a => !TeamsText.IsImage(a)).ToList();

        var (images, failed) = await UploadImagesAsync(imageUrls, ct);
        var unreachable = imageAttachments.Where(a => string.IsNullOrEmpty(a.PreviewUrl) && failed.Contains(a.ShareUrl!)).ToList();
        files.AddRange(unreachable);
        if (files.Count > 0)
            text += $"\n{(files.Count == 1 ? "Attachment" : "Attachments")}: " + string.Join(", ", files.Select(FileLink));
        var lost = failed.Count - unreachable.Count;
        if (lost > 0)
            text += $"\n_({lost} image{(lost == 1 ? "" : "s")} could not be forwarded)_";
        return new SlackContent(text, images);
    }

    private static string FileLink(AttachmentDto file) =>
        file.ShareUrl is null ? TeamsText.EscapeMrkdwn(file.Name) : $"<{file.ShareUrl}|{TeamsText.EscapeMrkdwn(file.Name)}>";

    /// <summary>圖片經 gateway 抓下來、上傳 Slack，回傳 file id 與沒轉成的網址（含超過張數上限的）；同一張圖（編輯時）不重傳。</summary>
    private async Task<(IReadOnlyList<string> FileIds, IReadOnlyList<string> Failed)> UploadImagesAsync(IReadOnlyList<string> urls, CancellationToken ct)
    {
        var fileIds = new List<string>();
        var failed = urls.Skip(MaxImagesPerMessage).ToList();
        foreach (var url in urls.Take(MaxImagesPerMessage))
        {
            if (!_uploadedImages.TryGetValue(url, out var fileId))
            {
                fileId = await UploadImageAsync(url, ct);
                if (fileId is null)
                {
                    failed.Add(url);
                    continue;
                }
                if (_uploadedImages.Count >= MaxUploadedImages)
                    _uploadedImages.Clear();
                _uploadedImages[url] = fileId;
            }
            fileIds.Add(fileId);
        }
        return (fileIds, failed);
    }

    private async Task<string?> UploadImageAsync(string url, CancellationToken ct)
    {
        try
        {
            // 訊息給的是 Teams 的預覽縮圖，先抓原圖；抓不到或格式 Slack 顯示不了（例如原檔是 webp）才退回預覽圖。
            // OneDrive 分享連結本來就是原檔，直接抓
            var image = TeamsText.FullSizeImageUrl(url) is { } original ? await FetchImageAsync(original, ct) : null;
            image ??= await FetchImageAsync(url, ct);
            return image is { } found ? await slack.UploadFileAsync(found.Bytes, $"teams-image{found.Extension}", ct) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Relaying an image failed: {Url}", url);
            return null;
        }
    }

    /// <summary>經 gateway 抓一張圖；抓不到、或不是 Slack image block 能顯示的格式回 null。</summary>
    private async Task<(byte[] Bytes, string Extension)?> FetchImageAsync(string url, CancellationToken ct)
    {
        if (await media.GetAsync(url, ct) is not { } image)
            return null;
        if (ImageExtension(image.ContentType) is { } ext)
            return (image.Bytes, ext);
        logger.LogWarning("Image type {ContentType} can't be shown in a Slack image block: {Url}", image.ContentType, url);
        return null;
    }

    // image block 的 slack_file 只支援 png / jpg / gif
    private static string? ImageExtension(string contentType) => contentType switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        _ => null,
    };

    /// <summary>要貼到 Slack 的內容：文字 + 已上傳圖片的 Slack file id。</summary>
    private readonly record struct SlackContent(string Text, IReadOnlyList<string> Images);
}
