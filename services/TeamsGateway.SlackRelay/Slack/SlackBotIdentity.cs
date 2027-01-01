namespace TeamsGateway.SlackRelay.Slack;

/// <summary>
/// Who the relay's own Slack bot is (<c>auth.test</c>), remembered once found.
/// The user id recognizes @bot and the status emoji the bot added; the bot id recognizes which messages in a channel it
/// posted itself. Another app in the same channel (such as another bot for local development) may have metadata in the
/// same format, and only accepting its own keeps it from taking what another one relayed for its own.
/// </summary>
public sealed class SlackBotIdentity(SlackClient slack, ILogger<SlackBotIdentity> logger)
{
    // A reference type: when another thread sees something other than null, both fields are certainly written (writing
    // a struct is not done in one go).
    private BotIdentity? _identity;

    /// <summary>
    /// Throws when it cannot be found (for the caller to retry or report) rather than returning null: if the filter for
    /// reading metadata were off because it could not be found for a moment, what another bot posted would be taken for
    /// our own again. Only when Slack returns a user id without a bot id is <see cref="BotIdentity.BotId"/> null (no
    /// filter).
    /// </summary>
    public async Task<BotIdentity> RequireAsync(CancellationToken ct) => _identity ??= await slack.GetBotIdentityAsync(ct);

    /// <summary>
    /// Returns null when it cannot be found: for recognizing @bot / emoji, where not found counts as not ours (nothing
    /// is sent by mistake).
    /// </summary>
    public async Task<BotIdentity?> GetAsync(CancellationToken ct)
    {
        try
        {
            return await RequireAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Slack auth.test failed; can't tell which bot this is yet");
            return null;
        }
    }
}

/// <summary>The bot's user id (<c>U…</c>) and bot id (<c>B…</c>, the <c>bot_id</c> on messages it posts).</summary>
public sealed record BotIdentity(string UserId, string? BotId);
