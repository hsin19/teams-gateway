using System.Security.Claims;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// Which chats this identity can touch (ADR 0015): only those an API key was limited to when it was created, or all of
/// them without a limit.
/// Computed from the <see cref="ClaimsPrincipal"/>, which both REST handlers and MCP tools have at hand, so both use
/// the same.
/// "All" has to be said explicitly by whoever authenticates, with <see cref="ClaimsFor"/>; an identity that says
/// nothing can touch no chat.
/// </summary>
public sealed class ChatAccess
{
    private const string ChatClaim = "chat";
    private const string AllChatsClaim = "all_chats";

    private readonly HashSet<string>? _chats;

    private ChatAccess(HashSet<string>? chats) => _chats = chats;

    /// <summary>
    /// The claims put in the principal when authenticating. Null <paramref name="chats"/> = all, empty = none.
    /// </summary>
    public static IEnumerable<Claim> ClaimsFor(IEnumerable<string>? chats) =>
        chats?.Select(chat => new Claim(ChatClaim, chat)) ?? [new Claim(AllChatsClaim, "true")];

    public static ChatAccess Of(ClaimsPrincipal user)
    {
        var chats = user.FindAll(ChatClaim).Select(c => c.Value).ToHashSet();
        return new ChatAccess(chats.Count == 0 && user.HasClaim(AllChatsClaim, "true") ? null : chats);
    }

    /// <summary>Whether it is limited to some chats.</summary>
    public bool Restricted => _chats is not null;

    /// <summary>
    /// The chats to actually look at: of the ones asked for, those within reach; without any, everything within reach.
    /// Null = no limit, empty = not one.
    /// Asking for one out of reach is not an error; to say so, check with <see cref="Allows"/> first.
    /// </summary>
    public IReadOnlyCollection<string>? Narrow(IReadOnlyCollection<string>? requested) =>
        requested is { Count: > 0 } ? [.. requested.Where(Allows)] : _chats;

    public bool Allows(string chatId) => _chats is null || _chats.Contains(chatId);

    public static string Denied(string chatId) => $"This API key can't access chat {chatId}";
}
