using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Flows;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Apis;

/// <summary><c>/admin</c>：綁定帳號、管理 API key。帶 <c>X-Admin-Token</c>。</summary>
public static class AdminApi
{
    public static RouteGroupBuilder MapAdminApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin").RequireAuthorization(GatewayRoles.Admin).WithTags("Admin");

        // 第一次綁定：把瀏覽器匯出的登入 cookie（spike/http_refresh.py export 的格式）PUT 進來
        admin.MapPut("/login-cookies", async Task<Results<Ok<ImportedCookies>, BadRequest<ApiError>>> (HttpRequest request, SecureStore store, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body);
            var json = await reader.ReadToEndAsync(ct);
            List<LoginCookie>? cookies;
            try
            {
                cookies = JsonSerializer.Deserialize(json, TeamsJsonContext.Default.ListLoginCookie);
            }
            catch (JsonException)
            {
                return TypedResults.BadRequest(new ApiError("Not a valid cookie JSON array"));
            }
            if (cookies is not { Count: > 0 })
                return TypedResults.BadRequest(new ApiError("The cookie array is empty"));

            await store.SetAsync(TeamsAuthConstants.CookieSecureKey, json, ct);
            return TypedResults.Ok(new ImportedCookies(cookies.Count));
        })
        .WithSummary("Import login cookies")
        .WithDescription("One-time bootstrap: stores the Teams login cookies exported from a browser, encrypted, and exchanges them for a skypetoken automatically from then on. "
            + "They last about a year; import them again when they expire.");

        admin.MapGet("/auth", async (SkypeTokenProvider tokens, SecureStore store, CancellationToken ct) =>
        {
            var hasCookies = await store.GetAsync(TeamsAuthConstants.CookieSecureKey, ct) is not null;
            var current = tokens.Current;
            return TypedResults.Ok(new AuthInfo(hasCookies, current?.SkypeId, current?.ExpiresAt));
        })
        .WithSummary("Show the auth state");

        admin.MapPost("/auth/refresh", async Task<Results<Ok<TokenInfo>, ProblemHttpResult>> (SkypeTokenProvider tokens, CancellationToken ct) =>
        {
            try
            {
                var token = await tokens.RefreshAsync(ct: ct);
                return TypedResults.Ok(new TokenInfo(token.SkypeId, token.ExpiresAt));
            }
            catch (InvalidOperationException ex)
            {
                return TypedResults.Problem($"Could not get a skypetoken: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        })
        .WithSummary("Force a skypetoken refresh")
        .WithDescription("Checks that the login cookies still work: ok if a token comes back, a failure means they need importing again.");

        admin.MapPost("/api-keys", async Task<Results<Ok<CreatedApiKey>, BadRequest<ApiError>>> (CreateApiKeyRequest body, ApiKeyService keys, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name))
                return TypedResults.BadRequest(new ApiError("name is required"));
            // 空清單看不出是「全部」還是「都不行」：不猜
            if (body.Chats is { Count: 0 })
                return TypedResults.BadRequest(new ApiError("chats is empty: list the chats this key may access, or omit it for all"));
            if (body.Chats?.Where(c => c is null || !ChatsvcClient.IsThreadId(c)).ToList() is [var invalid, ..])
                return TypedResults.BadRequest(new ApiError($"chats takes chat ids (19:…), not names: '{invalid}'"));
            var (key, raw) = await keys.CreateAsync(body.Name, body.ReadOnly, body.Chats, ct);
            // 明文只回這一次
            return TypedResults.Ok(new CreatedApiKey(key.Id, key.Name, raw, key.ReadOnly, key.Chats));
        })
        .WithSummary("Create an API key")
        .WithDescription("For subscribers (relay / clients) to call /v1 and /mcp. `readOnly` keys can't send, edit or delete messages; `chats` (chat ids) limits the key to those chats, omit it for all. "
            + "The plaintext `apiKey` is returned only this once.");

        admin.MapGet("/api-keys", async (ApiKeyService keys, CancellationToken ct) =>
        {
            var all = await keys.ListAsync(ct);
            return TypedResults.Ok<IReadOnlyList<ApiKeyInfo>>(all.Select(k => new ApiKeyInfo(k.Id, k.Name, k.CreatedAt, k.RevokedAt, k.ReadOnly, k.Chats)).ToList());
        })
        .WithSummary("List API keys");

        admin.MapDelete("/api-keys/{id:guid}", async Task<Results<NoContent, NotFound>> (Guid id, ApiKeyService keys, CancellationToken ct) =>
            await keys.RevokeAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound())
        .WithSummary("Revoke an API key");

        // 訂閱對話：gateway 只追 / 存訂閱中的對話（Trouter 會推帳號所有對話，但只有這些入庫）
        admin.MapGet("/subscriptions", async (IDbContextFactory<GatewayDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var subs = await db.Conversations.Where(c => c.Subscribed)
                .Select(c => new SubscriptionInfo(c.Id, c.Topic, c.LastMessageId, c.UpdatedAt)).ToListAsync(ct);
            return TypedResults.Ok<IReadOnlyList<SubscriptionInfo>>(subs);
        })
        .WithSummary("List subscribed chats");

        // chat 可給 id 或群名；訂閱後同步回補歷史（預設一週）
        admin.MapPut("/subscriptions", async Task<Results<Ok<SubscribedConversation>, NotFound<ApiError>, BadRequest<ApiError>>> (
            SubscribeRequest body, ChatsvcClient chatsvc, IDbContextFactory<GatewayDbContext> factory, Backfiller backfiller, CancellationToken ct) =>
        {
            var chats = await chatsvc.GetConversationsAsync(ct);
            ConversationDto hit;
            if (ChatsvcClient.IsThreadId(body.Chat))
                hit = chats.FirstOrDefault(c => c.Id == body.Chat) ?? new ConversationDto(body.Chat, null, null, null);
            else
            {
                var hits = ChatsvcClient.MatchByName(chats, body.Chat);
                if (hits.Count == 0)
                    return TypedResults.NotFound(new ApiError($"No chat named '{body.Chat}'"));
                if (hits.Count > 1)
                    return TypedResults.BadRequest(new ApiError(ChatsvcClient.Ambiguous(body.Chat, hits)));
                hit = hits[0];
            }

            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                var conv = await db.Conversations.FindAsync([hit.Id], ct);
                if (conv is null)
                    db.Conversations.Add(new Conversation { Id = hit.Id, Topic = hit.Topic, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
                else
                {
                    if (!conv.Subscribed)
                        conv.SyncedThrough = null;
                    conv.Subscribed = true;
                    conv.Topic = hit.Topic ?? conv.Topic;
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                }
                await db.SaveChangesAsync(ct);
            }

            await backfiller.BackfillAsync(hit.Id, publishGap: false, ct); // 回補歷史（只存不發）
            return TypedResults.Ok(new SubscribedConversation(hit.Id, hit.Topic));
        })
        .WithSummary("Subscribe to a chat")
        .WithDescription("`chat` is a chat id or a group name. Subscribing backfills the history (a week by default) before returning; "
            + "new messages then go to SSE / webhooks.");

        admin.MapDelete("/subscriptions/{id}", async Task<Results<NoContent, NotFound>> (string id, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var conv = await db.Conversations.FindAsync([id], ct);
            if (conv is null || !conv.Subscribed)
                return TypedResults.NotFound();
            conv.Subscribed = false; // 保留已存的歷史
            await db.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        })
        .WithSummary("Unsubscribe from a chat")
        .WithDescription("Stops following the chat but keeps the stored history.");

        return admin;
    }
}
