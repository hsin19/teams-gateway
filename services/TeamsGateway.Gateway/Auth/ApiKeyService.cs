using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// Subscribers' API keys: creating one returns the plain text once, and the database only stores its SHA-256 hash.
/// </summary>
public sealed class ApiKeyService(IDbContextFactory<GatewayDbContext> factory)
{
    public const string Prefix = "tgw_";

    /// <param name="readOnly">Cannot send, edit or delete messages.</param>
    /// <param name="chats">Can only touch these chats; null = all.</param>
    public async Task<(ApiKey Key, string Raw)> CreateAsync(string name, bool readOnly = false, IReadOnlyList<string>? chats = null, CancellationToken ct = default)
    {
        var raw = Prefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var key = new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = name,
            KeyHash = Hash(raw),
            ReadOnly = readOnly,
            Chats = chats?.Distinct().ToList(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await using var db = await factory.CreateDbContextAsync(ct);
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(ct);
        return (key, raw);
    }

    public async Task<ApiKey?> ValidateAsync(string raw, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(raw) || !raw.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var hash = Hash(raw);
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ApiKeys.FirstOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAt == null, ct);
    }

    /// <summary>
    /// Whether the key is still valid (exists and has not been revoked). For long connections (SSE) to check regularly.
    /// </summary>
    public async Task<bool> IsActiveAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ApiKeys.AnyAsync(k => k.Id == id && k.RevokedAt == null, ct);
    }

    public async Task<IReadOnlyList<ApiKey>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ApiKeys.OrderBy(k => k.CreatedAt).ToListAsync(ct);
    }

    public async Task<bool> RevokeAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var key = await db.ApiKeys.FindAsync([id], ct);
        if (key is null || key.RevokedAt is not null)
            return false;
        key.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
