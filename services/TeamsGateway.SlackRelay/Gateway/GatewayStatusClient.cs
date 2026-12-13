using System.Net.Http.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>查 gateway 的 <c>/v1/status</c>（Teams 認證健康、綁的帳號）與 <c>/v1/chats</c>（對話名稱，啟動時印路由用）。</summary>
public sealed class GatewayStatusClient(HttpClient http, ILogger<GatewayStatusClient> logger)
{
    /// <summary>
    /// true=Teams 認證正常、false=失效（cookie 死了）、null=查不到（gateway 不可達）。
    /// null 刻意跟 false 分開：gateway 連不上是另一種問題，不該當成「認證失效」去告警。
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

    /// <summary>gateway 綁的帳號的 MRI；gateway 還沒換到 token、連不上、或是還沒有這個欄位的舊版時回 null。</summary>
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

    /// <summary>帳號的 Teams 對話 id → 名稱（1:1 沒有名稱，是 null）；查不到回 null，只拿來印 log。</summary>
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
