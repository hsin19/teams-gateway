using Microsoft.AspNetCore.DataProtection;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// A webhook's HMAC key is encrypted before it is stored (with DataProtection, like the login cookies), so a leaked
/// database file is not enough to forge signatures.
/// A stored value starts with <see cref="Prefix"/>, which tells that it has this format.
/// </summary>
public sealed class WebhookSecretProtector(IDataProtectionProvider dp)
{
    private const string Prefix = "dp:";
    private readonly IDataProtector _protector = dp.CreateProtector("teams-gateway.webhook-secrets");

    public string? Protect(string? secret) => string.IsNullOrEmpty(secret) ? null : Prefix + _protector.Protect(secret);

    public string? Unprotect(string? stored) =>
        stored is null ? null
        : stored.StartsWith(Prefix, StringComparison.Ordinal) ? _protector.Unprotect(stored[Prefix.Length..])
        : throw new InvalidOperationException("The stored webhook secret is not in the encrypted format");
}
