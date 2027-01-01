using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary>
/// TypedResults put response schemas into the OpenAPI document (anonymous objects used to be returned, and /scalar didn't show what a response looks like).
/// The fixture turns reflection off, so a generated document also means that every type the schemas use is in the source-gen context.
/// </summary>
public sealed class OpenApiTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    [Theory]
    [InlineData("/v1/status", "get", "200")]
    [InlineData("/v1/chats", "get", "200")]
    [InlineData("/v1/chats/{id}/messages", "get", "200")]
    [InlineData("/v1/chats/{id}/messages", "get", "400")]
    [InlineData("/v1/chats/{id}/messages/{messageId}", "put", "409")]
    [InlineData("/v1/chats/{id}/messages/{messageId}", "delete", "404")]
    [InlineData("/v1/messages/{messageId}/revisions", "get", "200")]
    [InlineData("/v1/webhooks", "post", "200")]
    [InlineData("/admin/api-keys", "post", "200")]
    [InlineData("/admin/subscriptions", "get", "200")]
    public async Task Responses_have_json_schemas(string path, string method, string status)
    {
        var ct = TestContext.Current.CancellationToken;
        using var doc = JsonDocument.Parse(await fx.CreateClient().GetStringAsync("/openapi/v1.json", ct));

        var response = doc.RootElement.GetProperty("paths").GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty(status);

        Assert.True(response.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _));
    }

    // The root redirects to the API docs, so the gateway's link in the Aspire dashboard opens them
    [Fact]
    public async Task Root_redirects_to_scalar()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fx.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/", ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/scalar", response.Headers.Location?.OriginalString);
    }

    // Public document endpoints have a short Cache-Control (with SWR) for browsers and CDNs / reverse proxies; the 302 redirect gets no ETag
    [Theory]
    [InlineData("/")]
    [InlineData("/scalar")]
    [InlineData("/scalar/")]
    [InlineData("/openapi/v1.json")]
    public async Task Public_docs_emit_public_cache_control(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fx.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(path, ct);

        Assert.True((int)response.StatusCode is >= 200 and < 400);
        var cacheControl = response.Headers.CacheControl;
        Assert.NotNull(cacheControl);
        Assert.True(cacheControl.Public);
        Assert.Equal(TimeSpan.FromSeconds(60), cacheControl.MaxAge);
        Assert.Equal(TimeSpan.FromSeconds(60), cacheControl.SharedMaxAge);
        Assert.Contains(cacheControl.Extensions, ext => ext.Name == "stale-while-revalidate" && ext.Value == "300");

        if (response.StatusCode == HttpStatusCode.OK)
            Assert.NotNull(response.Headers.ETag);
        else
            Assert.Null(response.Headers.ETag);
    }

    // Revalidating with a matching If-None-Match gives 304 right away (with ETag and Cache-Control, so caches can renew it); another scheme never matches by mistake
    [Theory]
    [InlineData("/scalar/")]
    [InlineData("/openapi/v1.json")]
    public async Task Public_docs_revalidate_with_etag_and_return_304(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fx.CreateClient();

        using var initial = await client.GetAsync(path, ct);
        initial.EnsureSuccessStatusCode();
        var etag = initial.Headers.ETag;
        Assert.NotNull(etag);
        Assert.True(etag.IsWeak);

        using var revalidate = new HttpRequestMessage(HttpMethod.Get, path);
        revalidate.Headers.IfNoneMatch.Add(etag);
        using var notModified = await client.SendAsync(revalidate, ct);

        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal(etag, notModified.Headers.ETag);
        Assert.Equal(TimeSpan.FromSeconds(60), notModified.Headers.CacheControl?.SharedMaxAge);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync(ct));

        // On https (another servers URL in the OpenAPI document) the ETag is different, so it must not be 304
        using var differentScheme = new HttpRequestMessage(HttpMethod.Get, $"https://localhost{path}");
        differentScheme.Headers.IfNoneMatch.Add(etag);
        using var fresh = await client.SendAsync(differentScheme, ct);

        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.NotEqual(etag, fresh.Headers.ETag);
    }

    // * means "any version will do": with a 304, someone who never had the content would get nothing
    [Fact]
    public async Task Wildcard_if_none_match_still_gets_the_document()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/openapi/v1.json");
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");

        using var response = await fx.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Scalar's own JS already comes with no-cache + ETag and must not be overridden; endpoints that aren't documents must not get public caching
    [Fact]
    public async Task Cache_control_preserves_scalar_assets_and_skips_non_doc_endpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fx.CreateClient();

        using var asset = await client.GetAsync("/scalar/scalar.js", ct);
        asset.EnsureSuccessStatusCode();
        Assert.True(asset.Headers.CacheControl?.NoCache);
        Assert.NotNull(asset.Headers.ETag);

        using var health = await client.GetAsync("/health", ct);
        health.EnsureSuccessStatusCode();
        Assert.False(health.Headers.CacheControl?.Public ?? false);
    }
}
