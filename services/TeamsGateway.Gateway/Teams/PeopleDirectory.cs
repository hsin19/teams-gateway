using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;

namespace TeamsGateway.Gateway.Teams;

/// <summary>Finds the current display names in Teams by account (MRI).</summary>
public interface IPeopleDirectory
{
    /// <summary>
    /// Only those that were found are in the result; the ones not found, or whose query failed, are missing from it,
    /// without an exception.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> DisplayNamesAsync(IReadOnlyCollection<string> mris, CancellationToken ct);
}

/// <summary>
/// Calls <c>mt/beta/users/fetchShortProfile</c>, which the web version uses for people it does not know
/// (spike/profiles.py): several at once, with the MT Bearer token and the skypetoken (the skypetoken alone gets a 401).
/// What was found is kept for a day, since names rarely change, and nobody is looked up twice.
/// The caller (ingest) waits for it before writing the message (without holding the write lock, so it does not block
/// other messages): each query is limited to <see cref="Budget"/>, and beyond that counts as not found, so the
/// message's event is not held up long by a name.
/// Getting a token has no time limit: canceling it halfway could lose login cookies that were just rotated, and others
/// need the token anyway.
/// </summary>
public sealed class PeopleDirectory(IHttpClientFactory httpFactory, SkypeTokenProvider tokens, ILogger<PeopleDirectory> logger) : IPeopleDirectory
{
    internal const string Url = "https://teams.live.com/api/mt/beta/users/fetchShortProfile"
        + "?isMailAddress=false&enableGuest=true&skypeTeamsInfo=true&canBeSmtpAddress=false"
        + "&includeIBBarredUsers=false&includeDisabledAccounts=false&ggEnabled=true";

    private static readonly TimeSpan CacheFor = TimeSpan.FromDays(1);
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(5);
    private const int MaxCached = 5000;

    private readonly ConcurrentDictionary<string, (string Name, DateTimeOffset At)> _cache = new();

    public async Task<IReadOnlyDictionary<string, string>> DisplayNamesAsync(IReadOnlyCollection<string> mris, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var result = new Dictionary<string, string>();
        var missing = new List<string>();
        foreach (var mri in mris.Distinct())
        {
            if (_cache.TryGetValue(mri, out var hit) && now - hit.At < CacheFor)
                result[mri] = hit.Name;
            else
                missing.Add(mri);
        }
        if (missing.Count == 0)
            return result;

        try
        {
            var http = httpFactory.CreateClient(nameof(PeopleDirectory));
            var token = await tokens.GetAsync(ct);
            var fetched = await FetchWithinBudgetAsync(http, token, missing, ct);
            if (fetched is null) // 401: the token expired, get a new one and try once more
            {
                token = await tokens.RefreshAsync(token.Token, ct);
                fetched = await FetchWithinBudgetAsync(http, token, missing, ct) ?? new Dictionary<string, string>();
            }
            if (_cache.Count >= MaxCached)
                _cache.Clear();
            foreach (var (mri, name) in fetched)
            {
                _cache[mri] = (name, now);
                result[mri] = name;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Looking up display names for {Count} people failed", missing.Count);
        }
        return result;
    }

    private async Task<IReadOnlyDictionary<string, string>?> FetchWithinBudgetAsync(
        HttpClient http, SkypeToken token, IReadOnlyCollection<string> mris, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        return await FetchAsync(http, token, mris, budget.Token);
    }

    /// <summary>
    /// Calls fetchShortProfile once; a 401 returns null, for the caller to get a new token and retry. Without an MT
    /// token (an old one) it cannot query, and returns an empty result.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string>?> FetchAsync(
        HttpClient http, SkypeToken token, IReadOnlyCollection<string> mris, CancellationToken ct)
    {
        if (token.MtToken is null)
            return new Dictionary<string, string>();

        using var request = new HttpRequestMessage(HttpMethod.Post, Url)
        {
            Content = JsonContent.Create(mris.ToList(), TeamsJsonContext.Default.ListString),
        };
        request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token.MtToken}");
        request.Headers.TryAddWithoutValidation("x-skypetoken", token.Token);
        request.Headers.TryAddWithoutValidation("x-ms-client-type", "cdlworker");
        request.Headers.TryAddWithoutValidation("x-ms-client-version", TeamsAuthConstants.ClientVersion);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return null;
        response.EnsureSuccessStatusCode();

        var profiles = await response.Content.ReadFromJsonAsync(TeamsJsonContext.Default.ShortProfiles, ct);
        var names = new Dictionary<string, string>();
        foreach (var profile in profiles?.Value ?? [])
            if (profile is { Mri: { } mri, DisplayName: { } name } && !string.IsNullOrWhiteSpace(name))
                names[mri] = name;
        return names;
    }
}
