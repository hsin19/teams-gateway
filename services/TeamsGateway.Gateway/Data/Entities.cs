namespace TeamsGateway.Gateway.Data;

/// <summary>
/// A Teams chat (group / 1:1): the gateway's list of subscriptions, plus how far each chat is synced
/// (<see cref="SyncedThrough"/>).
/// </summary>
public sealed class Conversation
{
    /// <summary>The Teams thread id, such as <c>19:...@thread.v2</c>.</summary>
    public required string Id { get; set; }
    public string? Topic { get; set; }
    public string? ThreadType { get; set; }
    /// <summary>
    /// The id of the last new message an event was published for, only shown in <c>/admin/subscriptions</c>; catch-up
    /// goes by <see cref="SyncedThrough"/>, not by this.
    /// </summary>
    public string? LastMessageId { get; set; }
    /// <summary>Whether the gateway takes this chat's pushes.</summary>
    public bool Subscribed { get; set; }
    /// <summary>
    /// The time it is fully synced to (every message before it is stored). Only a backfill or a poll, which fetch a
    /// whole stretch, move it forward; single messages pushed by Trouter do not. So after a restart or sleep the gap is
    /// filled from here, and a new message that arrives first cannot make it skip anything.
    /// </summary>
    public DateTimeOffset? SyncedThrough { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ICollection<MessageEvent> Messages { get; set; } = [];
}

/// <summary>
/// A received message. Its primary key is the Teams message id, so duplicates cannot exist. SSE / webhooks read
/// <see cref="PublishedEvent"/>, not this table.
/// </summary>
public sealed class MessageEvent
{
    /// <summary>The Teams message id (an increasing timestamp as a string).</summary>
    public required string Id { get; set; }
    public required string ConversationId { get; set; }
    /// <summary>
    /// The sender's MRI, such as <c>8:live:...</c>. Your own messages are pushed back too, and this tells them apart.
    /// </summary>
    public string? SenderMri { get; set; }
    public string? SenderName { get; set; }
    public string? MessageType { get; set; }
    public string? Content { get; set; }
    public long SequenceId { get; set; }
    /// <summary>
    /// The message's version (a new message = its Id). It goes up with any change, a reaction included. When it does,
    /// compare the visible content: only if that changed is it an edit / deletion, otherwise it is just a reaction (see
    /// <c>MessageIngestor</c>).
    /// </summary>
    public long Version { get; set; }
    public bool Edited { get; set; }
    public bool Deleted { get; set; }
    public DateTimeOffset ComposeTime { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    /// <summary>When it was last updated (received, or changed by an edit).</summary>
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>The original resource JSON, kept for fuller parsing later.</summary>
    public required string RawJson { get; set; }
    /// <summary>
    /// The plain text that search compares with (normalized by <see cref="Data.SearchText"/>); null = stored before
    /// this column was added and not filled in yet (<c>SearchTextBackfillService</c>).
    /// </summary>
    public string? SearchText { get; set; }

    public Conversation? Conversation { get; set; }
    public ICollection<MessageRevision> Revisions { get; set; } = [];
}

/// <summary>
/// A message's version from before an edit / deletion, kept as its edit history (for auditing; search only looks at the
/// current version).
/// </summary>
public sealed class MessageRevision
{
    public required string MessageId { get; set; }
    /// <summary>The number of this replaced version.</summary>
    public long Version { get; set; }
    public string? Content { get; set; }
    public required string RawJson { get; set; }
    /// <summary>When the new version replaced it.</summary>
    public DateTimeOffset SupersededAt { get; set; }

    public MessageEvent? Message { get; set; }
}

/// <summary>
/// The log of every event published to subscribers (new message / edit / deletion / reaction). <see cref="Seq"/> is the
/// SSE event id: a reconnect with <c>Last-Event-ID</c> catches up from it, unaffected by edits reusing the same message
/// id. Backfilled history that is stored but not published does not get in here.
/// </summary>
public sealed class PublishedEvent
{
    /// <summary>An auto-incremented number (SQLite AUTOINCREMENT, never reused).</summary>
    public long Seq { get; set; }
    /// <summary>
    /// The kind of event (the SSE event name): <c>message</c> or <c>reaction</c>, see <c>EventKinds</c>.
    /// </summary>
    public string Kind { get; set; } = "message";
    public required string MessageId { get; set; }
    public required string ConversationId { get; set; }
    /// <summary>
    /// The JSON that is sent: the fields of <c>MessageDto</c> or <c>ReactionDto</c> (by <see cref="Kind"/>) +
    /// <c>schemaVersion</c> + <c>raw</c>. Every transport sends it as it is.
    /// </summary>
    public required string Payload { get; set; }
    /// <summary>
    /// The version of <see cref="Payload"/>'s format (<c>EventSchema.Version</c>), so a transport that puts it in a
    /// header (webhook, broker) does not have to parse the payload.
    /// </summary>
    public int SchemaVersion { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>A subscriber's API key. Only the hash is stored.</summary>
public sealed class ApiKey
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string KeyHash { get; set; }
    /// <summary>Can only read, not send, edit or delete messages as the linked account (ADR 0015).</summary>
    public bool ReadOnly { get; set; }
    /// <summary>Can only touch these chats (thread ids); null = all.</summary>
    public List<string>? Chats { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public ICollection<WebhookSubscription> Webhooks { get; set; } = [];
}

/// <summary>
/// A webhook subscription of an API key: POSTs when a chat (null = every subscribed chat) has a new message.
/// </summary>
public sealed class WebhookSubscription
{
    public Guid Id { get; set; }
    public Guid ApiKeyId { get; set; }
    public string? ConversationId { get; set; }
    public required string TargetUrl { get; set; }
    /// <summary>The key for the HMAC signature.</summary>
    public string? Secret { get; set; }
    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>
    /// The delivery cursor: the number of the last event delivered (or skipped because it is of another chat).
    /// Registering sets it to the newest number at that time, so only later events are delivered.
    /// </summary>
    public long DeliveredSeq { get; set; }

    public ApiKey? ApiKey { get; set; }
}

/// <summary>
/// Encrypted sensitive data: the value is encrypted with ASP.NET DataProtection before it is stored. Only the login
/// cookies for now; the skypetoken stays in memory, and after a restart the cookies are exchanged for a new one.
/// </summary>
public sealed class SecureValue
{
    /// <summary>Only <c>login-cookies</c> for now.</summary>
    public required string Key { get; set; }
    public required string Protected { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
