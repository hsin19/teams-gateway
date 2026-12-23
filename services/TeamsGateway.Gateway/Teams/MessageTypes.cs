namespace TeamsGateway.Gateway.Teams;

/// <summary>Teams 訊息的 <c>messagetype</c>。gateway 只處理有文字內容的兩種，其他的入不了庫、也不發給訂閱者。</summary>
internal static class MessageTypes
{
    /// <summary>一般訊息：純文字或 HTML（含圖片、附件、引用）。</summary>
    public static bool IsSupported(string? type) => type is "Text" or "RichText/Html";

    /// <summary>「正在輸入」之類的控制訊號，不是訊息。</summary>
    public static bool IsControl(string? type) => type?.StartsWith("Control/", StringComparison.Ordinal) == true;

    /// <summary>系統訊息：加人、退出、改群名之類。</summary>
    public static bool IsThreadActivity(string? type) => type?.StartsWith("ThreadActivity/", StringComparison.Ordinal) == true;
}
