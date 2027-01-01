namespace TeamsGateway.SlackRelay.Gateway;

/// <summary>
/// Which Teams account the gateway is linked to (<c>accountMri</c> in <c>/v1/status</c>), remembered once found.
/// When a message sent by this account (from Slack, another API key, or MCP) is pushed back and relayed, its metadata
/// is marked <c>from_self</c>:
/// an agent reading the channel uses it to tell that our own side sent it, rather than take it for something new from
/// the others.
/// When it cannot be found (the gateway has no token yet, or cannot be reached) it counts as not ours for now, and is
/// looked up again with the next message: a missing mark only loses a hint, and does not affect relaying.
/// </summary>
public sealed class TeamsAccount(GatewayStatusClient gateway)
{
    private string? _mri;

    public async Task<bool> IsSelfAsync(string? from, CancellationToken ct) =>
        !string.IsNullOrEmpty(from) && from == (_mri ??= await gateway.GetAccountMriAsync(ct));
}
