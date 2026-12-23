using System.Security.Claims;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// 這個身分能碰哪些對話（ADR 0015）：API key 建立時限定了對話就只有那些，沒限定就是全部。
/// 從 <see cref="ClaimsPrincipal"/> 算，不用 <see cref="CurrentUser"/>：MCP tool 跑在 SDK 自己開的 scope 裡，那裡的 CurrentUser 是空的。
/// </summary>
public sealed class ChatAccess
{
    public const string ChatClaim = "chat";

    private readonly HashSet<string>? _chats;

    private ChatAccess(HashSet<string>? chats) => _chats = chats;

    public static ChatAccess Of(ClaimsPrincipal? user)
    {
        var chats = user?.FindAll(ChatClaim).Select(c => c.Value).ToHashSet() ?? [];
        return new ChatAccess(chats.Count == 0 ? null : chats);
    }

    /// <summary>有沒有限定對話。</summary>
    public bool Restricted => _chats is not null;

    /// <summary>實際要看哪些對話：有指名就是指名的（先用 <see cref="Allows"/> 檢查過），沒有就是碰得到的全部。null = 不限。</summary>
    public IReadOnlyCollection<string>? Narrow(IReadOnlyCollection<string>? requested) => requested is { Count: > 0 } ? requested : _chats;

    public bool Allows(string chatId) => _chats is null || _chats.Contains(chatId);

    public static string Denied(string chatId) => $"This API key can't access chat {chatId}";
}
