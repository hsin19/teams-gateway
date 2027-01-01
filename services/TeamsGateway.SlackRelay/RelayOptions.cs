namespace TeamsGateway.SlackRelay;

/// <summary>
/// Bound to the <c>Relay</c> settings section. Secrets (the gateway's API key, the Slack bot token) come from env /
/// user-secrets, not from appsettings.
/// </summary>
public sealed class RelayOptions
{
    /// <summary>
    /// Where events come from (ADR 0006, <c>IEventSource</c>): only <c>Sse</c> for now (the gateway's
    /// <c>/v1/events</c>).
    /// </summary>
    public string Source { get; set; } = "Sse";

    public GatewaySettings Gateway { get; set; } = new();
    public SlackSettings Slack { get; set; } = new();
    public LinkSettings Links { get; set; } = new();

    public sealed class LinkSettings
    {
        /// <summary>
        /// How far back to load the message links from Slack's history at startup (for reply links / updates in place);
        /// anything older is left alone.
        /// </summary>
        public int RetentionHours { get; set; } = 24;
    }

    public sealed class GatewaySettings
    {
        public string BaseUrl { get; set; } = "http://localhost:5199";
        public string? ApiKey { get; set; }
    }

    public sealed class SlackSettings
    {
        public string? BotToken { get; set; }
        /// <summary>
        /// Chats that are not in <see cref="Routes"/> go to this channel (a channel id, see
        /// <see cref="ChannelRoute.Channel"/>); null = not relayed.
        /// </summary>
        public string? DefaultChannel { get; set; }
        /// <summary>
        /// The routes, Teams chat → Slack channel.
        /// A list and not a dict: a Teams chat id has a <c>:</c>, which .NET config would split at as its hierarchy
        /// separator when it is the key of a config dict.
        /// </summary>
        public List<ChannelRoute> Routes { get; set; } = [];

        /// <summary>
        /// The app-level token for Socket Mode (<c>xapp-…</c>, <c>connections:write</c>). Only when it is set is
        /// sending from Slack to Teams on (ADR 0012); without it the relay only relays.
        /// </summary>
        public string? AppToken { get; set; }

        /// <summary>
        /// The Slack user ids that may speak as the Teams account the gateway is linked to. Empty = nobody can send.
        /// </summary>
        public List<string> Senders { get; set; } = [];

        public const string DefaultSentEmoji = "outbox_tray";

        /// <summary>
        /// The emoji the bot also adds to a message for show after it was sent to Teams (without colons). Whatever it
        /// is, the fixed <c>outbox_tray</c> is always added (preventing duplicates relies on it);
        /// a custom emoji has to be uploaded by hand first, and when Slack does not know the name there is only
        /// <c>outbox_tray</c>.
        /// </summary>
        public string SentEmoji { get; set; } = DefaultSentEmoji;
    }

    public sealed class ChannelRoute
    {
        /// <summary>The Teams chat id (<c>19:…@thread.v2</c> / <c>@thread.skype</c>).</summary>
        public string Chat { get; set; } = "";
        /// <summary>
        /// The Slack channel id (<c>C…</c>). Only an id works: apart from posting a new message, updating in place,
        /// reacting and reading the history all need the id;
        /// it also stays the same when the channel is renamed. For the names, see what <c>RouteLogger</c> logs at
        /// startup.
        /// </summary>
        public string Channel { get; set; } = "";
    }
}
