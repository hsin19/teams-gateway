using System.Security.Claims;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// 這個身分能碰哪些對話（ADR 0015）：API key 建立時限定了對話就只有那些，沒限定就是全部。
/// 從 <see cref="ClaimsPrincipal"/> 算：REST 的 handler 與 MCP tool 都直接拿得到，兩邊同一套。
/// 「全部」要由認證的那一方用 <see cref="ClaimsFor"/> 明講；什麼都沒帶的身分一個對話都碰不到。
/// </summary>
public sealed class ChatAccess
{
    private const string ChatClaim = "chat";
    private const string AllChatsClaim = "all_chats";

    private readonly HashSet<string>? _chats;

    private ChatAccess(HashSet<string>? chats) => _chats = chats;

    /// <summary>認證時放進 principal 的 claim。<paramref name="chats"/> 是 null = 全部，空的 = 都不行。</summary>
    public static IEnumerable<Claim> ClaimsFor(IEnumerable<string>? chats) =>
        chats?.Select(chat => new Claim(ChatClaim, chat)) ?? [new Claim(AllChatsClaim, "true")];

    public static ChatAccess Of(ClaimsPrincipal user)
    {
        var chats = user.FindAll(ChatClaim).Select(c => c.Value).ToHashSet();
        return new ChatAccess(chats.Count == 0 && user.HasClaim(AllChatsClaim, "true") ? null : chats);
    }

    /// <summary>有沒有限定對話。</summary>
    public bool Restricted => _chats is not null;

    /// <summary>
    /// 實際要看哪些對話：有指名就是指名的裡面碰得到的，沒有就是碰得到的全部。null = 不限，空的 = 一個都沒有。
    /// 指名了碰不到的不會報錯，要明講就先用 <see cref="Allows"/> 檢查。
    /// </summary>
    public IReadOnlyCollection<string>? Narrow(IReadOnlyCollection<string>? requested) =>
        requested is { Count: > 0 } ? [.. requested.Where(Allows)] : _chats;

    public bool Allows(string chatId) => _chats is null || _chats.Contains(chatId);

    public static string Denied(string chatId) => $"This API key can't access chat {chatId}";
}
