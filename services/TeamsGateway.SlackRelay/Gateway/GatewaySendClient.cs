using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TeamsGateway.Contracts;

namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// Sends to Teams through the gateway (<c>POST /v1/chats/{id}/messages</c>), and when the result is unclear, looks in
/// the chat whether it was delivered (ADR 0012);
/// also syncs edits / deletions made on Slack after sending (ADR 0013).
/// </summary>
public sealed class GatewaySendClient(HttpClient http, ILogger<GatewaySendClient> logger)
{
    /// <summary>
    /// Sends a message. A 4xx from the gateway = the request itself is wrong, and it was certainly not sent
    /// (<see cref="SendStatus.Rejected"/>);
    /// after a timeout, a 5xx or no connection it may have been delivered (<see cref="SendStatus.Unknown"/>), and the
    /// caller has to call <see cref="FindSentAsync"/> before sending again.
    /// </summary>
    public async Task<SendOutcome> SendAsync(string chat, SendMessageRequest request, CancellationToken ct)
    {
        try
        {
            using var resp = await http.PostAsJsonAsync($"/v1/chats/{Uri.EscapeDataString(chat)}/messages", request,
                ContractsJsonContext.Default.SendMessageRequest, ct);
            if (resp.IsSuccessStatusCode)
            {
                var result = await resp.Content.ReadFromJsonAsync(ContractsJsonContext.Default.SendMessageResult, ct);
                return new SendOutcome(SendStatus.Sent, result?.MessageId, null);
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            var error = $"HTTP {(int)resp.StatusCode}{(body.Length > 0 ? $": {(body.Length > 200 ? body[..200] : body)}" : "")}";
            return new SendOutcome((int)resp.StatusCode is >= 400 and < 500 ? SendStatus.Rejected : SendStatus.Unknown, null, error);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Sending to Teams chat {Chat} got no answer from the gateway", chat);
            return new SendOutcome(SendStatus.Unknown, null, ex.Message);
        }
    }

    /// <summary>
    /// The most pages to go through (200 messages each); when <c>notBefore</c> is not reached by then, the search
    /// counts as unfinished.
    /// </summary>
    internal const int MaxSearchPages = 40;

    /// <summary>
    /// The message in the chat with this <paramref name="clientMessageId"/>; null when there certainly is none. One
    /// deleted in Teams is found too (its content is empty, <c>Deleted</c> is set, and the clientMessageId is still
    /// there).
    /// It only pages back to before <paramref name="notBefore"/> (the earliest time it can have been sent; null =
    /// unknown), or to the start of the chat (no next page, or an empty one). The gateway being down, a cursor that
    /// repeats, or not getting there in <see cref="MaxSearchPages"/> pages all throw (the result is unclear, not "not
    /// sent").
    /// </summary>
    public async Task<MessageDto?> FindSentAsync(string chat, string clientMessageId, DateTimeOffset? notBefore, CancellationToken ct)
    {
        // When to stop goes by version, not by composetime: chatsvc's order is untested, and old messages that were
        // changed recently may come first; a version is never lower than the id.
        var cutoff = notBefore?.ToUnixTimeMilliseconds();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        for (var pages = 0; pages < MaxSearchPages; pages++)
        {
            var url = $"/v1/chats/{Uri.EscapeDataString(chat)}/messages?limit=200"
                      + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var page = await http.GetFromJsonAsync(url, ContractsJsonContext.Default.MessagePage, ct)
                       ?? throw new InvalidDataException("The gateway returned an empty message page.");
            if (page.Messages.FirstOrDefault(m => m.ClientMessageId == clientMessageId) is { } sent)
                return sent;
            if (page.NextCursor is null || page.Messages.Count == 0
                || page.Messages.Any(m => m.Version > 0 && m.Version < cutoff))
                return null;
            if (!seenCursors.Add(page.NextCursor))
                throw new InvalidDataException("The gateway repeated a message-page cursor.");
            cursor = page.NextCursor;
        }
        throw new InvalidDataException($"Searched {MaxSearchPages} pages without reaching the earliest time the message could have been sent.");
    }

    /// <summary>
    /// Edits a message we sent ourselves (<c>PUT /v1/chats/{id}/messages/{messageId}</c>, ADR 0013). Unlike sending,
    /// doing it again is safe (it replaces the whole message), so there is no need to check first: on a failure, let
    /// the person retry.
    /// </summary>
    public Task<ChangeOutcome> EditAsync(string chat, string messageId, EditMessageRequest request, CancellationToken ct) =>
        ChangeAsync("Editing", chat, messageId,
            () => http.PutAsJsonAsync(MessageUrl(chat, messageId), request, ContractsJsonContext.Default.EditMessageRequest, ct), ct);

    /// <summary>
    /// Deletes a message we sent ourselves (<c>DELETE</c>, ADR 0013). Deleting twice succeeds too, so this can be
    /// retried right away as well.
    /// </summary>
    public Task<ChangeOutcome> DeleteAsync(string chat, string messageId, CancellationToken ct) =>
        ChangeAsync("Deleting", chat, messageId, () => http.DeleteAsync(MessageUrl(chat, messageId), ct), ct);

    private async Task<ChangeOutcome> ChangeAsync(string what, string chat, string messageId, Func<Task<HttpResponseMessage>> call, CancellationToken ct)
    {
        try
        {
            using var resp = await call();
            if (resp.IsSuccessStatusCode)
                return new ChangeOutcome(null, null);
            var body = await resp.Content.ReadAsStringAsync(ct);
            var gone = resp.StatusCode == HttpStatusCode.Conflict || (resp.StatusCode == HttpStatusCode.NotFound && IsApiError(body));
            return new ChangeOutcome(resp.StatusCode, $"HTTP {(int)resp.StatusCode}{(body.Length > 0 ? $": {(body.Length > 200 ? body[..200] : body)}" : "")}", gone);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "{What} Teams message {MessageId} in chat {Chat} got no answer from the gateway", what, messageId, chat);
            return new ChangeOutcome(null, ex.Message);
        }
    }

    private static string MessageUrl(string chat, string messageId) =>
        $"/v1/chats/{Uri.EscapeDataString(chat)}/messages/{Uri.EscapeDataString(messageId)}";

    private static bool IsApiError(string body)
    {
        try
        {
            return JsonSerializer.Deserialize(body, ContractsJsonContext.Default.ApiError) is { Error: not null };
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// The result of an edit / a deletion: a null <c>Error</c> = success. <c>Status</c> is the gateway's status code (null
/// without a connection).
/// <c>Gone</c> = Teams does not have the message (404) or it is deleted already (409), and a retry is no use; any other
/// 4xx means that the request itself is wrong, which needs no retry either.
/// </summary>
public readonly record struct ChangeOutcome(HttpStatusCode? Status, string? Error, bool Gone = false)
{
    public bool Ok => Error is null;

    public bool Retryable => !Ok && !Gone && Status is not (>= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError);
}

public enum SendStatus
{
    Sent,
    Rejected,
    Unknown,
}

/// <summary>
/// The result of sending. <c>MessageId</c> is the id Teams gave the new message (null when the gateway returned none);
/// <c>Error</c> is the reason of a failure, for people to read.
/// </summary>
public readonly record struct SendOutcome(SendStatus Status, string? MessageId, string? Error);
