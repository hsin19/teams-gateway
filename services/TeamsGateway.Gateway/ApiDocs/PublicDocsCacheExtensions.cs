using System.Security.Cryptography;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace TeamsGateway.Gateway.ApiDocs;

/// <summary>
/// A short cache and a weak ETag by version for the public API docs (<c>/</c>, <c>/scalar</c>, <c>/openapi</c>):
/// after the TTL a cache revalidates with <c>If-None-Match</c>, and the same version gets a 304 right away (without
/// even computing the OpenAPI JSON);
/// a response that has <c>Cache-Control</c> / <c>ETag</c> already (such as Scalar's built-in JS) or is a 4xx/5xx is
/// left as it is.
/// </summary>
public static class PublicDocsCacheExtensions
{
    private const string CacheControl = "public, max-age=60, s-maxage=60, stale-while-revalidate=300";

    public static TBuilder WithPublicDocsCache<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(PublicDocsCacheMetadata.Instance);

    public static WebApplication UsePublicDocsCache(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<PublicDocsCacheMetadata>() is null)
                return next(context);

            var etag = ComputeETag(context);
            if (MatchesIfNoneMatch(context.Request, etag))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                context.Response.Headers.CacheControl = CacheControl;
                context.Response.Headers.ETag = etag.ToString();
                return Task.CompletedTask;
            }

            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode is >= 200 and < 400
                    && context.Response.Headers.CacheControl.Count == 0)
                {
                    context.Response.Headers.CacheControl = CacheControl;
                }
                if (context.Response.StatusCode == StatusCodes.Status200OK
                    && context.Response.Headers.ETag.Count == 0)
                {
                    context.Response.Headers.ETag = etag.ToString();
                }
                return Task.CompletedTask;
            });

            return next(context);
        });
        return app;
    }

    private static EntityTagHeaderValue ComputeETag(HttpContext context)
    {
        // The docs of one build (version + commit) never change, but the servers URL in OpenAPI follows the Scheme /
        // Host, so Scheme, Host and Path all go into the short hash, to avoid a wrong 304 across protocols or paths.
        var input = $"{context.Request.Scheme}|{context.Request.Host.Value}|{context.Request.Path.Value}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..8];
        return new EntityTagHeaderValue($"\"{AppVersion.Value}-{hash}\"", isWeak: true);
    }

    private static bool MatchesIfNoneMatch(HttpRequest request, EntityTagHeaderValue etag)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            return false;
        foreach (var tag in request.GetTypedHeaders().IfNoneMatch)
        {
            if (!tag.Equals(EntityTagHeaderValue.Any) && tag.Compare(etag, useStrongComparison: false))
                return true;
        }
        return false;
    }

    private sealed class PublicDocsCacheMetadata
    {
        public static readonly PublicDocsCacheMetadata Instance = new();
    }
}
