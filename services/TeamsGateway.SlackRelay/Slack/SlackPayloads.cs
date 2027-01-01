using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsGateway.SlackRelay.Slack;

// The request / response types of the Slack Web API. Slack uses snake_case, which SlackJsonContext's naming policy
// converts for all of them, so no JsonPropertyName is needed on each.

/// <summary>
/// The body of <c>chat.postMessage</c> / <c>chat.update</c>; null fields are not sent (without images there are no
/// blocks, and a new message has no ts).
/// </summary>
internal sealed record SlackMessageRequest(
    string Channel,
    string Text,
    IReadOnlyList<SlackBlock>? Blocks = null,
    string? Ts = null,
    string? ThreadTs = null,
    SlackMetadata? Metadata = null);

/// <summary>
/// A Block Kit block, flattened into one type: section (mrkdwn text), image (refers to an uploaded Slack file), actions
/// (the buttons of a send confirmation, see <see cref="SlackButton"/>).
/// </summary>
internal sealed record SlackBlock(
    string Type, SlackText? Text = null, SlackFileRef? SlackFile = null, string? AltText = null, IReadOnlyList<SlackButton>? Elements = null)
{
    public static SlackBlock Section(string mrkdwn) => new("section", new SlackText("mrkdwn", mrkdwn));

    public static SlackBlock Image(string fileId) => new("image", SlackFile: new SlackFileRef(fileId), AltText: "image");

    public static SlackBlock Actions(params IReadOnlyList<SlackButton> buttons) => new("actions", Elements: buttons);
}

internal sealed record SlackText(string Type, string Text);

/// <summary>
/// A button: <c>ActionId</c> decides what pressing it does, and <c>Value</c> carries the message it is about (see
/// <c>SlackSender</c>).
/// </summary>
internal sealed record SlackButton(SlackText Text, string ActionId, string Value, string? Style = null, string Type = "button")
{
    public static SlackButton Of(string label, string actionId, string value, string? style = null) =>
        new(new SlackText("plain_text", label), actionId, value, style);
}

internal sealed record SlackFileRef(string Id);

/// <summary>
/// A message's metadata: a relayed message (<c>teams_relay</c>) has the Teams id / version, read back from Slack's
/// history on a restart to rebuild the links;
/// a reaction note (<c>teams_reaction</c>) has the gateway's event number, so that one sent again is recognized as
/// posted;
/// the "Edited / Deleted in Teams" posted when a message a person sent from Slack was changed in Teams
/// (<c>teams_edit_note</c>) has the Teams id / version, so it is not posted again after a restart;
/// the old version kept in the thread before an edit (<c>teams_archive</c>) has the Teams id / the old version's
/// number, so it is not posted again when a timeout is retried.
/// </summary>
internal sealed record SlackMetadata(string? EventType, SlackRelayPayload? EventPayload);

/// <summary>
/// <c>Chat</c>: the id of the chat the Teams message is in, which tells where a reply from Slack goes (a channel may
/// map to several chats).
/// <c>FromSelf</c>: the sender is the account the gateway is linked to (see <see cref="TeamsAccount"/>); only there, as
/// true, when that is so.
/// </summary>
internal sealed record SlackRelayPayload(string? TeamsId, long? Version, long? Seq = null, string? Chat = null, bool? FromSelf = null);

internal sealed record JoinRequest(string Channel);

/// <summary><c>reactions.add</c> / <c>reactions.remove</c>: adds / removes an emoji on a message.</summary>
internal sealed record ReactionRequest(string Channel, string Timestamp, string Name);

/// <summary>One item in the <c>files</c> field (a JSON string) of <c>files.completeUploadExternal</c>.</summary>
internal sealed record UploadedFile(string Id, string Title);

internal sealed record PostResponse(bool Ok, string? Ts, string? Error);

internal sealed record UploadTicketResponse(bool Ok, string? UploadUrl, string? FileId, string? Error);

internal sealed record PermalinkResponse(bool Ok, string? Permalink, string? Error);

internal sealed record HistoryResponse(bool Ok, HistoryMessage[]? Messages, ResponseMetadata? ResponseMetadata, string? Error);

/// <summary>
/// A message as returned when reading the history, one message, or <c>reactions.get</c>, and also the new and old
/// versions in a <c>message_changed</c> event.
/// <c>Blocks</c> is the rich_text of a message a person posted (kept as it is for <c>SlackRichText</c> to convert);
/// <c>User</c> is the author (a bot's messages have <c>BotId</c>).
/// With <c>Edited</c>, a person changed the content; a <c>Subtype</c> of <c>tombstone</c> = a top-level message with
/// replies was deleted (only "This message was deleted." is left).
/// </summary>
internal sealed record HistoryMessage(
    string? Ts,
    string? Text,
    SlackMetadata? Metadata,
    string? User = null,
    string? BotId = null,
    string? ThreadTs = null,
    JsonElement? Blocks = null,
    SlackReaction[]? Reactions = null,
    SlackFileInfo[]? Files = null,
    string? Subtype = null,
    SlackEdited? Edited = null);

internal sealed record SlackEdited(string? User, string? Ts);

internal sealed record SlackReaction(string? Name, string[]? Users, int Count);

internal sealed record SlackFileInfo(string? Name);

internal sealed record ResponseMetadata(string? NextCursor);

/// <summary><c>conversations.info</c>: only the channel's name is used.</summary>
internal sealed record ChannelInfoResponse(bool Ok, SlackChannel? Channel, string? Error);

internal sealed record SlackChannel(string? Id, string? Name);

/// <summary><c>auth.test</c>: the bot's own user id.</summary>
internal sealed record AuthTestResponse(bool Ok, string? UserId, string? BotId, string? Error);

/// <summary><c>chat.postEphemeral</c>: only <c>User</c> can see it.</summary>
internal sealed record EphemeralRequest(string Channel, string User, string Text, IReadOnlyList<SlackBlock>? Blocks = null, string? ThreadTs = null);

/// <summary>Changes or deletes the ephemeral message through the interaction event's <c>response_url</c>.</summary>
internal sealed record ResponseUrlRequest(string? Text = null, IReadOnlyList<SlackBlock>? Blocks = null, bool? ReplaceOriginal = null, bool? DeleteOriginal = null);

/// <summary><c>reactions.get</c>: the message with its reactions.</summary>
internal sealed record ReactionsResponse(bool Ok, HistoryMessage? Message, string? Error);

/// <summary><c>users.info</c>: only the name is used.</summary>
internal sealed record UserInfoResponse(bool Ok, SlackUser? User, string? Error);

internal sealed record SlackUser(string? Name, string? RealName, SlackUserProfile? Profile);

internal sealed record SlackUserProfile(string? DisplayName, string? RealName);

/// <summary><c>apps.connections.open</c>: the URL of Socket Mode's WebSocket (valid only once).</summary>
internal sealed record ConnectionsOpenResponse(bool Ok, string? Url, string? Error);

/// <summary>
/// What Socket Mode receives: <c>hello</c>, <c>disconnect</c> (<c>Reason</c>), or <c>events_api</c> /
/// <c>interactive</c>, which need an ack (their <c>Payload</c> is an <see cref="EventCallback"/> / a
/// <see cref="BlockActionsPayload"/>).
/// </summary>
public sealed record SocketEnvelope(string? Type, string? EnvelopeId = null, JsonElement? Payload = null, string? Reason = null, int? RetryAttempt = null);

internal sealed record SocketAck(string EnvelopeId);

internal sealed record EventCallback(string? Type, string? EventId, SlackEvent? Event);

/// <summary>
/// The subscribed events: <c>app_mention</c>, and <c>message</c> from <c>message.channels</c> (only with a
/// <c>Subtype</c> of <c>message_changed</c> / <c>message_deleted</c>; the new and old versions are in <c>Message</c> /
/// <c>PreviousMessage</c>, and the deleted one is <c>DeletedTs</c>).
/// A <c>ThreadTs</c> that is there and differs from <c>Ts</c> = a reply in a thread.
/// </summary>
internal sealed record SlackEvent(
    string? Type,
    string? User,
    string? Text,
    string? Ts,
    string? Channel,
    string? ThreadTs = null,
    string? BotId = null,
    string? Subtype = null,
    HistoryMessage? Message = null,
    HistoryMessage? PreviousMessage = null,
    string? DeletedTs = null);

/// <summary>A button event.</summary>
internal sealed record BlockActionsPayload(string? Type, SlackIdRef? User, SlackIdRef? Channel, string? ResponseUrl, BlockAction[]? Actions);

internal sealed record SlackIdRef(string? Id);

internal sealed record BlockAction(string? ActionId, string? Value);

/// <summary>The Slack Web API's source-gen context: snake_case, nulls are not sent.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SlackMessageRequest))]
[JsonSerializable(typeof(IReadOnlyList<SlackBlock>))]
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(ReactionRequest))]
[JsonSerializable(typeof(UploadedFile[]))]
[JsonSerializable(typeof(PostResponse))]
[JsonSerializable(typeof(UploadTicketResponse))]
[JsonSerializable(typeof(PermalinkResponse))]
[JsonSerializable(typeof(HistoryResponse))]
[JsonSerializable(typeof(ChannelInfoResponse))]
[JsonSerializable(typeof(AuthTestResponse))]
[JsonSerializable(typeof(EphemeralRequest))]
[JsonSerializable(typeof(ResponseUrlRequest))]
[JsonSerializable(typeof(ReactionsResponse))]
[JsonSerializable(typeof(UserInfoResponse))]
[JsonSerializable(typeof(ConnectionsOpenResponse))]
[JsonSerializable(typeof(SocketEnvelope))]
[JsonSerializable(typeof(SocketAck))]
[JsonSerializable(typeof(EventCallback))]
[JsonSerializable(typeof(BlockActionsPayload))]
internal sealed partial class SlackJsonContext : JsonSerializerContext;
