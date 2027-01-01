using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Teams;

/// <summary>Messages stored in the database ↔ the public DTO.</summary>
internal static class StoredMessages
{
    /// <summary>Attachments have no column of their own; they come from the stored original JSON.</summary>
    public static MessageDto ToDto(MessageEvent m) => new(
        m.Id, m.ConversationId, m.SenderMri, m.SenderName, m.MessageType, m.Content, m.SequenceId, m.ComposeTime, m.Version, m.Edited, m.Deleted,
        ChatsvcClient.ParseAttachments(m.RawJson));

    /// <summary>
    /// The text stored in <see cref="MessageEvent.SearchText"/>: the visible body and the attachments' file names,
    /// without quotes (or every reply would match the sentence it quotes).
    /// </summary>
    public static string SearchTextOf(MessageDto m) =>
        SearchText.Normalize(string.Join('\n', [TeamsMessageText.OwnText(m), .. (m.Attachments ?? []).Select(a => a.Name)]));
}
