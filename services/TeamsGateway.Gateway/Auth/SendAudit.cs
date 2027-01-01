using System.Security.Claims;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// Who did what as the linked account: in Teams it all looks like the same account, and only here can you tell which
/// API key sent it.
/// Only the chat and the message id are logged, not the content.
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
