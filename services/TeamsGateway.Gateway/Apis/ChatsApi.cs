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

/// <summary>
/// <c>/v1</c>: the REST API for subscribers. Needs an API key (<c>Authorization: Bearer tgw_...</c>).
/// </summary>
public static class ChatsApi
{
    public static RouteGroupBuilder MapChatsApi(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").RequireAuthorization(GatewayRoles.Api);

        // The health of the Teams authentication: for subscribers (the relay) to notice that the cookies have expired
        // and alert.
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

        // Keys limited to some chats (ADR 0015) are stopped here, once: an endpoint added below later is covered too.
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
            if (body.ClientMessageId is { } clientMessageId && !ChatsvcClient.IsMessageId(clientMessageId))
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

        // Edit / delete a message the linked account sent: safe to send again (PUT replaces all of it, and deleting
        // twice succeeds too), and the result is pushed back as usual.
        chat.MapPut("/messages/{messageId}", async Task<Results<NoContent, BadRequest<ApiError>, NotFound<ApiError>, Conflict<ApiError>>> (
            string id, string messageId, EditMessageRequest body, ClaimsPrincipal user, ChatsvcClient chatsvc, IDbContextFactory<GatewayDbContext> factory,
            IOptions<GatewayOptions> options, SendAudit audit, CancellationToken ct) =>
        {
            var html = !string.IsNullOrWhiteSpace(body.Html);
            if (html == !string.IsNullOrWhiteSpace(body.Text))
                return TypedResults.BadRequest(new ApiError("Give either text or html"));
            if (!ChatsvcClient.IsMessageId(messageId))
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
            if (!ChatsvcClient.IsMessageId(messageId))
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

        // Only searches what is stored (subscribed chats, from the subscription on plus what was backfilled); to go
        // through the history in Teams, use messages above.
        v1.MapGet("/messages/search", async Task<Results<Ok<MessagePage>, BadRequest<ApiError>, JsonHttpResult<ApiError>>> (
            ClaimsPrincipal user, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct,
            string? q = null, string? chats = null, string? sender = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int? limit = null, string? cursor = null) =>
        {
            var terms = SearchText.Terms(q ?? "");
            if (MessageSearch.Reject(terms) is { } reason)
                return TypedResults.BadRequest(new ApiError($"q: {reason}"));
            if (!string.IsNullOrEmpty(cursor) && !ChatsvcClient.IsMessageId(cursor))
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
            $"Finds messages containing every word of `q` (space separated, at most {MessageSearch.MaxTerms}; case- and width-insensitive substrings of the text and attachment names, quotes excluded), newest first. "
            + "Only covers what the gateway has stored: subscribed chats, from the backfill at subscription on; deleted messages are left out. "
            + "Narrow with `chats` (comma separated ids), `sender` (part of the name, ignoring case, or the MRI), `since` / `until`; `limit` is 1-200 (default 30); "
            + "pass `nextCursor` as `cursor` for older matches.")
        .WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status403Forbidden, typeof(ApiError), ["application/json"]))
        .WithTags("Messages");

        // The edit history: the current version + the old ones it replaced (only for messages of subscribed chats, once
        // stored).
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

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// <c>replyToId</c> → the message to quote: it has to be one the gateway has received, in the same chat (the author
    /// and the preview come from the database). Both are null when it is not given.
    /// </summary>
    private static async Task<(QuotedMessage? Quote, ApiError? Error)> QuoteAsync(
        IDbContextFactory<GatewayDbContext> factory, string chat, string? replyToId, CancellationToken ct)
    {
        if (replyToId is null)
            return (null, null);
        await using var db = await factory.CreateDbContextAsync(ct);
        var quoted = ChatsvcClient.IsMessageId(replyToId) ? await db.MessageEvents.FindAsync([replyToId], ct) : null;
        return quoted is { SenderMri: { } senderMri } && quoted.ConversationId == chat
            ? (new QuotedMessage(quoted.Id, senderMri, quoted.SenderName, TeamsMessageText.QuotePreview(StoredMessages.ToDto(quoted))), null)
            : (null, new ApiError("replyToId must be a message in this chat that the gateway has received"));
    }
}
