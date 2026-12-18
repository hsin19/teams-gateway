using System.Security.Cryptography;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace TeamsGateway.Gateway.ApiDocs;

/// <summary>
/// 公開 API 文件（<c>/</c>、<c>/scalar</c>、<c>/openapi</c>）的短快取與版本弱 ETag：
/// TTL 到期後快取層帶 <c>If-None-Match</c> 驗證，沒換版直接回 304（連 OpenAPI JSON 都不用重算）；
/// 已有 <c>Cache-Control</c> / <c>ETag</c>（例如 Scalar 內建 JS）與 4xx/5xx 不覆寫。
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
        // 同一個 build（版號 + commit）產出的文件內容不變，但 OpenAPI 的 servers URL 會隨 Scheme / Host 變動，
        // 所以把 Scheme、Host、Path 一起混進短雜湊，避免跨協定或跨路徑誤回 304。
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
            // 不處理萬用字元 *（避免在進 endpoint 前把 404 誤判成 304）；只比對本 build 曾發過的具體 ETag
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
