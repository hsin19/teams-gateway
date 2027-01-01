namespace TeamsGateway.Gateway.Apis;

// The requests / responses of /admin. The admin endpoints are only for operations, not part of the public wire
// contract, so these stay in the gateway and not in Contracts.

/// <summary>
/// Creates an API key (ADR 0015). <c>ReadOnly</c>: cannot send, edit or delete messages. <c>Chats</c>: can only touch
/// these chats (thread ids; group names are not accepted, because they change), left out = all.
/// </summary>
public sealed record CreateApiKeyRequest(string Name, bool ReadOnly = false, IReadOnlyList<string>? Chats = null);

public sealed record SubscribeRequest(string Chat);

public sealed record ImportedCookies(int Imported);

public sealed record AuthInfo(bool HasCookies, string? SkypeId, DateTimeOffset? TokenExpiresAt);

public sealed record TokenInfo(string SkypeId, DateTimeOffset ExpiresAt);

/// <summary>A key that was just created; <c>ApiKey</c> is in plain text only this once.</summary>
public sealed record CreatedApiKey(Guid Id, string Name, string ApiKey, bool ReadOnly, IReadOnlyList<string>? Chats);

public sealed record ApiKeyInfo(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt, bool ReadOnly, IReadOnlyList<string>? Chats);

public sealed record SubscriptionInfo(string Id, string? Topic, string? LastMessageId, DateTimeOffset UpdatedAt);

public sealed record SubscribedConversation(string Id, string? Topic);
