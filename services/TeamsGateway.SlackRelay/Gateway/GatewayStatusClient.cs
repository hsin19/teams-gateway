using System.Net.Http.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// Queries the gateway's <c>/v1/status</c> (the health of the Teams authentication, the linked account) and
/// <c>/v1/chats</c> (the chats' names).
/// </summary>
public sealed class GatewayStatusClient(HttpClient http, ILogger<GatewayStatusClient> logger)
{
    /// <summary>
    /// true = the Teams authentication works, false = it does not (the cookies are dead), null = unknown (the gateway
    /// is unreachable).
    /// </summary>
    public async Task<bool?> IsTeamsAuthOkAsync(CancellationToken ct)
    {
        try
        {
            var status = await http.GetFromJsonAsync("/v1/status", ContractsJsonContext.Default.AuthStatusDto, ct);
            return status is null ? null : status.TeamsAuth == "ok";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Querying /v1/status failed; treating the auth state as unknown");
            return null;
        }
    }

    /// <summary>
    /// The MRI of the account the gateway is linked to; null when the gateway has no token yet, cannot be reached, or
    /// is an old version without this field.
    /// </summary>
    public async Task<string?> GetAccountMriAsync(CancellationToken ct)
    {
        try
        {
            return (await http.GetFromJsonAsync("/v1/status", ContractsJsonContext.Default.AuthStatusDto, ct))?.AccountMri;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Querying /v1/status failed; the gateway's account is unknown for now");
            return null;
        }
    }

    /// <summary>
    /// The account's Teams chat ids → names (a 1:1 chat has none, so it is null); null when they cannot be found. For
    /// logging the routes and for the group name in a send confirmation.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string?>?> GetChatTopicsAsync(CancellationToken ct)
    {
        try
        {
            var chats = await http.GetFromJsonAsync("/v1/chats", ContractsJsonContext.Default.IReadOnlyListConversationDto, ct) ?? [];
            return chats.DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.Topic);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Querying the gateway's /v1/chats failed; routes will show ids only");
            return null;
        }
    }
}
