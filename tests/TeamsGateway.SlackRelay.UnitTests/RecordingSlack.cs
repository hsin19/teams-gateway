using System.Net;
using System.Text;
using System.Text.Json;

namespace TeamsGateway.SlackRelay.UnitTests;

/// <summary>
/// Fake Slack Web API: records each call (method + JSON body; a body that isn't JSON is recorded as default) and always succeeds. auth.test returns the bot user <c>UBOT</c> (without a bot id = metadata isn't filtered),
/// and chat.getPermalink returns a permalink made from the ts.
/// For a particular response (such as the thread conversations.replies reads), put it in <see cref="Responses"/>.
/// </summary>
internal sealed class RecordingSlack : HttpMessageHandler
{
    public static string Permalink(string ts) => $"https://example.slack.com/archives/C1/p{ts.Replace(".", "")}";

    public List<(string Method, JsonElement Body)> Requests { get; } = [];

    /// <summary>method → the response's JSON.</summary>
    public Dictionary<string, string> Responses { get; } = [];

    /// <summary>Decides the response by the full URL (for the same method with different parameters); null falls back to <see cref="Responses"/> / the default.</summary>
    public Func<Uri, string?>? Respond { get; set; }

    /// <summary>Decides the response by method and JSON body (invalid_name for a certain emoji, say); null falls back to <see cref="Respond"/> and the rules after it.</summary>
    public Func<string, JsonElement, string?>? RespondToBody { get; set; }

    /// <summary>Waited for before responding (after the request is recorded): stops one of two parallel paths at a given step.</summary>
    public Func<string, JsonElement, CancellationToken, Task>? BeforeRespondAsync { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var method = request.RequestUri!.Segments[^1];
        // The steps of an image upload are a form / raw bytes, not JSON: recorded as default
        var body = request.Content?.Headers.ContentType?.MediaType == "application/json"
            ? JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement.Clone()
            : default;
        lock (Requests)
            Requests.Add((method, body));
        if (BeforeRespondAsync is { } hook)
            await hook(method, body, cancellationToken);
        var response = RespondToBody?.Invoke(method, body) ?? Respond?.Invoke(request.RequestUri) ?? (Responses.TryGetValue(method, out var canned) ? canned
            : method == "auth.test"
            ? """{"ok":true,"user_id":"UBOT"}"""
            : method == "chat.getPermalink"
            ? $$"""{"ok":true,"permalink":"{{Permalink(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["message_ts"]!)}}"}"""
            : """{"ok":true,"ts":"111.333"}""");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
    }
}
