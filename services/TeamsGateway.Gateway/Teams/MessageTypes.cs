namespace TeamsGateway.Gateway.Teams;

/// <summary>
/// A Teams message's <c>messagetype</c>. The gateway only handles the two with text content; the others are neither
/// stored nor sent to subscribers.
/// </summary>
internal static class MessageTypes
{
    /// <summary>An ordinary message: plain text or HTML (with images, attachments, quotes).</summary>
    public static bool IsSupported(string? type) => type is "Text" or "RichText/Html";

    /// <summary>Control signals such as "typing", not messages.</summary>
    public static bool IsControl(string? type) => type?.StartsWith("Control/", StringComparison.Ordinal) == true;

    /// <summary>System messages: someone added, someone left, the group renamed and so on.</summary>
    public static bool IsThreadActivity(string? type) => type?.StartsWith("ThreadActivity/", StringComparison.Ordinal) == true;
}
