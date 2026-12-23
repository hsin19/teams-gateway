using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Apis;

/// <summary><c>/v1</c>：給訂閱者的 REST。帶 API key（<c>Authorization: Bearer tgw_...</c>）。</summary>
public static class ChatsApi
{
    public static RouteGroupBuilder MapChatsApi(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").RequireAuthorization(GatewayRoles.Api);

        // Teams 認證健康：給訂閱者（relay）偵測 cookie 失效並告警
        v1.MapGet("/status", (SkypeTokenProvider tokens) => TypedResults.Ok(new AuthStatusDto(
            TeamsAuth: tokens.Healthy ? "ok" : "failed",
            LastTokenAt: tokens.LastSuccessAt,
            LastFailureAt: tokens.LastFailureAt,
            LastError: tokens.Healthy ? null : tokens.LastError,
            TokenExpiresAt: tokens.Current?.ExpiresAt,
            AccountMri: tokens.Current?.Mri)))
        .WithSummary("Teams auth health")
        .WithDescription("Whether the gateway's sign-in to Teams is working (the relay uses it to detect expired login cookies and alert), "
            + "and the MRI of the account it signs in as (null until it has a token): a message from that MRI was sent through the gateway.")
        .WithTags("Status");

        v1.MapGet("/chats", async (ClaimsPrincipal user, ChatsvcClient chatsvc, CancellationToken ct) =>
        {
            var access = ChatAccess.Of(user);
            return TypedResults.Ok<IReadOnlyList<ConversationDto>>([.. (await chatsvc.GetConversationsAsync(ct)).Where(c => access.Allows(c.Id))]);
        })
        .WithSummary("List chats")
        .WithDescription("Lists every Teams chat of the account (group / 1:1) that the API key can access.")
        .WithTags("Chats");

        // 限定對話的 key（ADR 0015）在這裡一次擋：之後在底下加端點也不會漏
        var chat = v1.MapGroup("/chats/{id}").AddEndpointFilter(async (context, next) =>
        {
            var id = (string)context.HttpContext.GetRouteValue("id")!;
            return ChatAccess.Of(context.HttpContext.User).Allows(id)
                ? await next(context)
                : TypedResults.Json(new ApiError(ChatAccess.Denied(id)), statusCode: StatusCodes.Status403Forbidden);
        })
        .WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status403Forbidden, typeof(ApiError), ["application/json"]));

        chat.MapGet("/messages", async Task<Results<Ok<MessagePage>, BadRequest<ApiError>>> (
            string id, ChatsvcClient chatsvc, CancellationToken ct, int? limit = null, string? cursor = null) =>
        {
            cursor = string.IsNullOrEmpty(cursor) ? null : cursor;
            if (cursor is not null && !chatsvc.IsValidCursor(id, cursor))
                return TypedResults.BadRequest(new ApiError("cursor must be the nextCursor of the previous page of this chat"));
            var page = await chatsvc.GetMessagesAsync(id, Math.Clamp(limit ?? 30, 1, 200), cursor, ct);
            return TypedResults.Ok(page);
        })
        .WithSummary("Read a chat's messages")
        .WithDescription("Reads live from chatsvc. `limit` is 1-200 (default 30); pass the previous page's `nextCursor` as `cursor` to page back to older messages.")
        .WithTags("Chats");

        chat.MapPost("/messages", async Task<Results<Ok<SendMessageResult>, BadRequest<ApiError>>> (
            string id, SendMessageRequest body, ClaimsPrincipal user, ChatsvcClient chatsvc, IDbContextFactory<GatewayDbContext> factory,
            IOptions<GatewayOptions> options, SendAudit audit, CancellationToken ct) =>
        {
            var html = !string.IsNullOrWhiteSpace(body.Html);
            if (html == !string.IsNullOrWhiteSpace(body.Text))
                return TypedResults.BadRequest(new ApiError("Give either text or html"));
            if (body.ClientMessageId is { } clientMessageId && !IsDigits(clientMessageId))
                return TypedResults.BadRequest(new ApiError("clientMessageId must be 1-19 digits"));
            var (quote, quoteError) = await QuoteAsync(factory, id, body.ReplyToId, ct);
            if (quoteError is not null)
                return TypedResults.BadRequest(quoteError);

            var message = new OutgoingMessage(html ? body.Html! : body.Text!, html, body.ClientMessageId, quote);
            var sent = await chatsvc.SendMessageAsync(id, message, options.Value.DisplayName, ct);
            audit.Sent(user, id, sent.MessageId);
            return TypedResults.Ok(sent);
        })
        .RequireAuthorization(GatewayRoles.Send)
        .WithSummary("Send a message to a chat")
        .WithDescription(
            "Sends as the bound account. Give `text` (plain) or `html` (sent as RichText/Html; escape it yourself). "
            + "`clientMessageId` (digits, optional) comes back on the message's events, so you can recognise your own sends; "
            + "`replyToId` sends a quote reply to a message the gateway has received in this chat. "
            + "Returns the `clientMessageId` and Teams' `messageId` for the new message.")
        .WithTags("Chats");

        // 改 / 刪綁定帳號自己發的訊息：重送安全（PUT 整則換掉、刪過的再刪也成功），結果照常推回來
        chat.MapPut("/messages/{messageId}", async Task<Results<NoContent, BadRequest<ApiError>, NotFound<ApiError>, Conflict<ApiError>>> (
            string id, string messageId, EditMessageRequest body, ClaimsPrincipal user, ChatsvcClient chatsvc, IDbContextFactory<GatewayDbContext> factory,
            IOptions<GatewayOptions> options, SendAudit audit, CancellationToken ct) =>
        {
            var html = !string.IsNullOrWhiteSpace(body.Html);
            if (html == !string.IsNullOrWhiteSpace(body.Text))
                return TypedResults.BadRequest(new ApiError("Give either text or html"));
            if (!IsDigits(messageId))
                return TypedResults.BadRequest(new ApiError("messageId must be a Teams message id (digits)"));
            var (quote, quoteError) = await QuoteAsync(factory, id, body.ReplyToId, ct);
            if (quoteError is not null)
                return TypedResults.BadRequest(quoteError);

            try
            {
                await chatsvc.EditMessageAsync(id, messageId, new OutgoingMessage(html ? body.Html! : body.Text!, html, Quote: quote), options.Value.DisplayName, ct);
            }
            catch (ChatsvcException ex) when (ex.Status == HttpStatusCode.NotFound)
            {
                return TypedResults.NotFound(new ApiError("No such message in this chat"));
            }
            catch (ChatsvcException ex) when (ex.SubCode == "MessageAlreadyDeleted")
            {
                return TypedResults.Conflict(new ApiError("The message was deleted in Teams, so it can't be edited"));
            }
            audit.Edited(user, id, messageId);
            return TypedResults.NoContent();
        })
        .RequireAuthorization(GatewayRoles.Send)
        .WithSummary("Edit a message the bound account sent")
        .WithDescription(
            "Replaces the whole message, like editing it in Teams. Give `text` or `html` as when sending; "
            + "if it was a quote reply, give `replyToId` again or it becomes a plain message. "
            + "404 if the chat has no such message, 409 if it was deleted. The edit comes back on the event stream like any other.")
        .WithTags("Chats");

        chat.MapDelete("/messages/{messageId}", async Task<Results<NoContent, BadRequest<ApiError>, NotFound<ApiError>>> (
            string id, string messageId, ClaimsPrincipal user, ChatsvcClient chatsvc, SendAudit audit, CancellationToken ct) =>
        {
            if (!IsDigits(messageId))
                return TypedResults.BadRequest(new ApiError("messageId must be a Teams message id (digits)"));
            try
            {
                await chatsvc.DeleteMessageAsync(id, messageId, ct);
            }
            catch (ChatsvcException ex) when (ex.Status == HttpStatusCode.NotFound)
            {
                return TypedResults.NotFound(new ApiError("No such message in this chat"));
            }
            audit.Deleted(user, id, messageId);
            return TypedResults.NoContent();
        })
        .RequireAuthorization(GatewayRoles.Send)
        .WithSummary("Delete a message the bound account sent")
        .WithDescription("Deleting an already deleted message succeeds again. 404 if the chat has no such message. The deletion comes back on the event stream.")
        .WithTags("Chats");

        // 只找存下來的（訂閱中的對話、訂閱之後加上回補的那段）；翻 Teams 上的歷史用上面的 messages
        v1.MapGet("/messages/search", async Task<Results<Ok<MessagePage>, BadRequest<ApiError>, JsonHttpResult<ApiError>>> (
            ClaimsPrincipal user, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct,
            string? q = null, string? chats = null, string? sender = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int? limit = null, string? cursor = null) =>
        {
            var terms = SearchText.Terms(q ?? "");
            if (terms.Count == 0)
                return TypedResults.BadRequest(new ApiError("q is required"));
            if (!string.IsNullOrEmpty(cursor) && !IsDigits(cursor))
                return TypedResults.BadRequest(new ApiError("cursor must be the nextCursor of the previous page"));
            var access = ChatAccess.Of(user);
            var requested = chats?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (requested?.FirstOrDefault(id => !access.Allows(id)) is { } denied)
                return TypedResults.Json(new ApiError(ChatAccess.Denied(denied)), statusCode: StatusCodes.Status403Forbidden);

            var (found, more) = await MessageSearch.FindAsync(factory, new MessageQuery(
                terms, Math.Clamp(limit ?? 30, 1, 200), access.Narrow(requested), NullIfBlank(sender), since, until, NullIfBlank(cursor)), ct);
            return TypedResults.Ok(new MessagePage(found.Select(StoredMessages.ToDto).ToList(), more ? found[^1].Id : null));
        })
        .WithSummary("Search stored messages")
        .WithDescription(
            "Finds messages containing every word of `q` (space separated; case- and width-insensitive substrings of the text and attachment names, quotes excluded), newest first. "
            + "Only covers what the gateway has stored: subscribed chats, from the backfill at subscription on; deleted messages are left out. "
            + "Narrow with `chats` (comma separated ids), `sender` (part of the name, or the MRI), `since` / `until`; `limit` is 1-200 (default 30); "
            + "pass `nextCursor` as `cursor` for older matches.")
        .WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status403Forbidden, typeof(ApiError), ["application/json"]))
        .WithTags("Messages");

        // 編輯歷史：目前版本 + 被取代的舊版本（只有訂閱對話、入庫後的訊息才有）
        v1.MapGet("/messages/{messageId}/revisions", async Task<Results<Ok<MessageRevisionsDto>, NotFound>> (
            string messageId, ClaimsPrincipal user, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var current = await db.MessageEvents.FindAsync([messageId], ct);
            if (current is null || !ChatAccess.Of(user).Allows(current.ConversationId))
                return TypedResults.NotFound();
            var revisions = await db.MessageRevisions
                .Where(r => r.MessageId == messageId)
                .OrderBy(r => r.Version)
                .Select(r => new RevisionDto(r.Version, r.Content, r.SupersededAt))
                .ToListAsync(ct);
            return TypedResults.Ok(new MessageRevisionsDto(
                new MessageVersionDto(current.Version, current.Content, current.Edited, current.Deleted, current.UpdatedAt),
                revisions));
        })
        .WithSummary("A message's edit history")
        .WithDescription("`current` (the current version) plus `revisions` (superseded versions, oldest first). Only for stored messages in subscribed chats.")
        .WithTags("Messages");

        v1.MapGet("/media", async Task<Results<FileContentHttpResult, BadRequest<ApiError>, ProblemHttpResult>> (
            string url, MediaClient media, CancellationToken ct) =>
        {
            if (!MediaClient.IsAllowed(url, out var uri))
                return TypedResults.BadRequest(new ApiError("Only Teams media URLs (https://*.asm.skype.com) and OneDrive share links (https://1drv.ms) are proxied"));
            try
            {
                var (bytes, contentType) = await media.GetAsync(uri, ct);
                return TypedResults.File(bytes, contentType);
            }
            catch (InvalidOperationException ex)
            {
                return TypedResults.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        })
        .WithSummary("Fetch a message image")
        .WithDescription("Fetches an image from a message: an inline image or attachment preview (`*.asm.skype.com`, not reachable without a Teams sign-in) using the gateway's Teams login, or the original of an attachment that only lives in OneDrive (its `https://1drv.ms` share link, fetched the way a signed-out browser opens it). Only those URLs are accepted.")
        .WithTags("Media");

        return v1;
    }

    private const int QuotePreviewChars = 120;

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Teams 訊息 id 與 clientmessageid 都是數字字串（最長 19 碼，放得進 long）。</summary>
    internal static bool IsDigits(string s) => s.Length is > 0 and <= 19 && s.All(char.IsAsciiDigit);

    /// <summary><c>replyToId</c> → 要引用的那則：要是 gateway 收過、同一個對話的訊息（作者與預覽從 DB 拿）。沒給就兩個都是 null。</summary>
    private static async Task<(QuotedMessage? Quote, ApiError? Error)> QuoteAsync(
        IDbContextFactory<GatewayDbContext> factory, string chat, string? replyToId, CancellationToken ct)
    {
        if (replyToId is null)
            return (null, null);
        await using var db = await factory.CreateDbContextAsync(ct);
        var quoted = IsDigits(replyToId) ? await db.MessageEvents.FindAsync([replyToId], ct) : null;
        return quoted is { SenderMri: { } senderMri } && quoted.ConversationId == chat
            ? (new QuotedMessage(quoted.Id, senderMri, quoted.SenderName, QuotePreview(quoted)), null)
            : (null, new ApiError("replyToId must be a message in this chat that the gateway has received"));
    }

    /// <summary>引用裡的預覽：跟 MCP 讀到的一樣是純文字，太長截斷。</summary>
    private static string QuotePreview(MessageEvent quoted)
    {
        var text = TeamsMessageText.Body(new MessageDto(
            quoted.Id, quoted.ConversationId, quoted.SenderMri, quoted.SenderName, quoted.MessageType, quoted.Content,
            quoted.SequenceId, quoted.ComposeTime));
        return text.Length > QuotePreviewChars ? $"{text[..QuotePreviewChars]}…" : text;
    }
}
