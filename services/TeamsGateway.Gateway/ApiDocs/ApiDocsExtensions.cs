using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace TeamsGateway.Gateway.ApiDocs;

public static class ApiDocsExtensions
{
    /// <summary>內建 OpenAPI + Scalar UI（/scalar）。</summary>
    public static void AddGatewayApiDocs(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, context, ct) =>
            {
                document.Info.Title = "teams-gateway";
                document.Info.Version = AppVersion.Value;
                document.Info.Description =
                    """
                    HTTP, SSE, and MCP gateway for personal Microsoft Teams.

                    - `/v1` and `/mcp` — subscriber API key (`Authorization: Bearer tgw_…`)
                    - `/admin` — `X-Admin-Token` (or a configured super-admin identity)

                    > **Why is this API reference public?** The source code and OpenAPI contract are open source, so hiding `/scalar` would only be security through obscurity. Every operational endpoint requires authentication.
                    """;

                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    Description = "Subscriber API key: Authorization: Bearer tgw_…",
                };
                document.Components.SecuritySchemes["AdminToken"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.ApiKey,
                    In = ParameterLocation.Header,
                    Name = "X-Admin-Token",
                    Description = "Token for the admin endpoints",
                };

                // 每個端點依路徑套對應 auth，Scalar 的 try-it 就會帶，不用手動貼 header
                var apiKey = new OpenApiSecuritySchemeReference("ApiKey", document);
                var adminToken = new OpenApiSecuritySchemeReference("AdminToken", document);
                foreach (var (path, item) in document.Paths)
                {
                    if (item.Operations is null)
                        continue;
                    var scheme = path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase) ? adminToken : apiKey;
                    foreach (var operation in item.Operations.Values)
                        operation.Security = [new OpenApiSecurityRequirement { [scheme] = [] }];
                }
                return Task.CompletedTask;
            });
        });
    }

    public static void MapGatewayApiDocs(this WebApplication app)
    {
        // 根目錄轉到 API doc，Aspire dashboard 上 gateway 的連結點進去就是文件；liveness 用 /alive、/health
        app.MapGet("/", () => TypedResults.Redirect("/scalar"))
            .ExcludeFromDescription()
            .WithPublicDocsCache();

        // API doc：/openapi/v1.json + Scalar UI /scalar（借 eShop：關掉預設字型下載，不打外部）
        app.MapOpenApi().WithPublicDocsCache();
        app.MapScalarApiReference(options => options.DefaultFonts = false).WithPublicDocsCache();
    }
}
