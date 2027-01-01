using System.Text.Json.Serialization;

namespace TeamsGateway.Contracts;

/// <summary>A chat, as the API shows it.</summary>
public sealed record ConversationDto(string Id, string? Topic, string? ThreadType, DateTimeOffset? LastMessageTime);

/// <summary>
/// A message, as the API shows it. <c>Version</c> goes up with any change to the message (a new message has its Id; a
/// reaction counts too); whether the content changed is in <c>Edited</c> / <c>Deleted</c>.
/// <c>Attachments</c> are the files sent with "Attach file" (not in <c>Content</c>, which is empty when there is only a
/// file).
/// <c>ClientMessageId</c> is the id the sender gave it (Teams keeps it as it is): for a message sent through the
/// gateway it is <see cref="SendMessageResult.ClientMessageId"/>, which is how a sender recognizes its own.
/// </summary>
public sealed record MessageDto(
    string Id,
    string ConversationId,
    string? From,
    string? FromName,
    string? Type,
    string? Content,
    long SequenceId,
    DateTimeOffset Time,
    long Version = 0,
    bool Edited = false,
    bool Deleted = false,
    IReadOnlyList<AttachmentDto>? Attachments = null,
    string? ClientMessageId = null);

/// <summary>
/// A message's attachment (personal Teams stores it in the sender's OneDrive). <c>PreviewUrl</c> is the preview Teams
/// makes (images only, and some that are only on OneDrive have none), fetched through <c>/v1/media</c> like an inline
/// image; <c>ShareUrl</c> is the OneDrive share link (<c>https://1drv.ms/…</c>), which <c>/v1/media</c> also takes, to
/// fetch the original of an image without a preview.
/// </summary>
public sealed record AttachmentDto(string Name, string? Type, string? PreviewUrl, string? ShareUrl);

/// <summary>
/// A page of messages; <see cref="NextCursor"/> is the cursor for the next query (towards older ones).
/// </summary>
public sealed record MessagePage(IReadOnlyList<MessageDto> Messages, string? NextCursor);

/// <summary>
/// Sends a message. Either <c>Text</c> or <c>Html</c>: <c>Html</c> is sent as <c>RichText/Html</c>, and escaping its
/// content is up to the caller.
/// <c>ClientMessageId</c> is made by the gateway when left out; when given, it has to be digits only, and the message
/// that is pushed back carries it (see <see cref="MessageDto.ClientMessageId"/>).
/// <c>ReplyToId</c> sends it as a quoted reply to that message, which has to be one the gateway has received, in the
/// same chat.
/// </summary>
public sealed record SendMessageRequest(string? Text = null, string? Html = null, string? ClientMessageId = null, string? ReplyToId = null);

/// <summary>
/// Edits a message the linked account sent, replacing all of it. Either <c>Text</c> or <c>Html</c>, as in
/// <see cref="SendMessageRequest"/>.
/// A message that was a quoted reply needs <c>ReplyToId</c> again: without it, it becomes an ordinary message (an edit
/// in Teams does not keep the quote).
/// </summary>
public sealed record EditMessageRequest(string? Text = null, string? Html = null, string? ReplyToId = null);

/// <summary>The SSE <c>event</c> name, also the value of a webhook's <c>X-TeamsGateway-Event</c> header.</summary>
public static class EventKinds
{
    /// <summary>A new message, an edit or a deletion; the data is a <see cref="MessageDto"/>.</summary>
    public const string Message = "message";

    /// <summary>Someone added or removed a reaction; the data is a <see cref="ReactionDto"/>.</summary>
    public const string Reaction = "reaction";
}

/// <summary>
/// The union of the gateway's event data (a C# 15 union type): a new message, an edit or a deletion
/// (<see cref="MessageDto"/>), or a change of reaction (<see cref="ReactionDto"/>).
/// </summary>
[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
public union EventPayload(MessageDto, ReactionDto);

/// <summary>
/// The version of the event payload's format (the event contract of ADR 0006). The SSE <c>data</c> and the webhook body
/// are the DTO's fields plus <c>schemaVersion</c> and <c>raw</c> (the original Teams message JSON); a webhook also has
/// it in the <c>X-TeamsGateway-Schema-Version</c> header.
/// Only an incompatible change raises it. Adding a field does not (consumers have to skip fields they do not know
/// anyway).
/// </summary>
public static class EventSchema
{
    public const int Version = 1;
}

/// <summary>
/// Someone added or removed a reaction on a message. <c>Emoji</c> is Teams' code for it, such as <c>heart</c>,
/// <c>like-tone2</c> (with a skin tone), or <c>1f440_eyes</c> (Unicode code point + name). <c>UserName</c> is null when
/// it cannot be found.
/// <c>Count</c> is how many people still have this reaction on it after the change (0 after a removal = nobody any
/// more).
/// </summary>
public sealed record ReactionDto(
    string MessageId,
    string ConversationId,
    string Emoji,
    string UserMri,
    string? UserName,
    bool Added,
    DateTimeOffset Time,
    int Count);

/// <summary>The API's error response: <c>{"error": "..."}</c>.</summary>
public sealed record ApiError(string Error);

/// <summary>
/// <c>GET /v1/messages/{id}/revisions</c>: the current version and the ones it replaced (oldest first).
/// </summary>
public sealed record MessageRevisionsDto(MessageVersionDto Current, IReadOnlyList<RevisionDto> Revisions);

public sealed record MessageVersionDto(long Version, string? Content, bool Edited, bool Deleted, DateTimeOffset UpdatedAt);

public sealed record RevisionDto(long Version, string? Content, DateTimeOffset SupersededAt);

/// <summary>
/// Registers a webhook. No <c>ConversationId</c> = every subscribed chat; it is signed with HMAC only when
/// <c>Secret</c> is given.
/// </summary>
public sealed record CreateWebhookRequest(string TargetUrl, string? ConversationId = null, string? Secret = null);

/// <summary>A webhook (the secret is not returned, only whether there is one).</summary>
public sealed record WebhookDto(Guid Id, string? ConversationId, string TargetUrl, bool HasSecret, bool Active, DateTimeOffset CreatedAt);

/// <summary>
/// <c>GET /v1/status</c>: whether the gateway's Teams authentication works. <c>TeamsAuth</c> is <c>ok</c> or
/// <c>failed</c>; a subscriber (the relay) uses it to notice that the login cookie has expired and to alert.
/// <c>AccountMri</c> is the account the gateway is linked to (<c>8:…</c>). A message whose <c>From</c> equals it was
/// sent by this account (from Slack, another API key or MCP alike); null until there is a token.
/// </summary>
public sealed record AuthStatusDto(
    string TeamsAuth,
    DateTimeOffset? LastTokenAt,
    DateTimeOffset? LastFailureAt,
    string? LastError,
    DateTimeOffset? TokenExpiresAt,
    string? AccountMri = null);

/// <summary>
/// The result of sending. <c>MessageId</c> is the id Teams gave the new message (the one in pushes and reads), or null
/// when Teams returned none.
/// </summary>
public sealed record SendMessageResult(string ClientMessageId, string? MessageId = null);
