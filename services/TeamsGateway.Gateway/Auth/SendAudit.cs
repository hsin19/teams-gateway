using System.Security.Claims;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// 誰用綁定的帳號做了什麼：在 Teams 上看起來都是同一個帳號，只有這裡分得出是哪把 API key 發的。
/// 只記對話與訊息 id，不記內容。
/// </summary>
public sealed class SendAudit(ILogger<SendAudit> logger)
{
    public void Sent(ClaimsPrincipal user, string chatId, string? messageId) => Record("sent", user, chatId, messageId);

    public void Edited(ClaimsPrincipal user, string chatId, string messageId) => Record("edited", user, chatId, messageId);

    public void Deleted(ClaimsPrincipal user, string chatId, string messageId) => Record("deleted", user, chatId, messageId);

    private void Record(string action, ClaimsPrincipal user, string chatId, string? messageId) =>
        logger.LogInformation("API key {KeyName} ({KeyId}) {Action} message {MessageId} in {Conversation}",
            user.Identity?.Name, user.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaim), action, messageId, chatId);
}
