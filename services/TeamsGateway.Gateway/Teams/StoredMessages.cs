using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Teams;

/// <summary>DB 存的訊息 ↔ 對外的 DTO。</summary>
internal static class StoredMessages
{
    /// <summary>附件沒有自己的欄位，從留存的原始 JSON 取。</summary>
    public static MessageDto ToDto(MessageEvent m) => new(
        m.Id, m.ConversationId, m.SenderMri, m.SenderName, m.MessageType, m.Content, m.SequenceId, m.ComposeTime, m.Version, m.Edited, m.Deleted,
        ChatsvcClient.ParseAttachments(m.RawJson));

    /// <summary>存進 <see cref="MessageEvent.SearchText"/> 的文字：看得到的內文與附件檔名，不含引用（不然每則回覆都會找到被引用的那句）。</summary>
    public static string SearchTextOf(MessageDto m) =>
        SearchText.Normalize(string.Join('\n', [TeamsMessageText.OwnText(m), .. (m.Attachments ?? []).Select(a => a.Name)]));
}
