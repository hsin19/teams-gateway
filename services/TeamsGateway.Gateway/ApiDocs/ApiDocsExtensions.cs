using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace TeamsGateway.Gateway.ApiDocs;

public static class ApiDocsExtensions
{
    /// <summary>The built-in OpenAPI + Scalar UI (/scalar).</summary>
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

                // Each endpoint gets the auth for its path, so Scalar's try-it sends it without pasting headers by
                // hand.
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
        // The root redirects to the API docs, so the gateway's link on the Aspire dashboard opens them; liveness uses
        // /alive and /health.
        app.MapGet("/", () => TypedResults.Redirect("/scalar"))
            .ExcludeFromDescription()
            .WithPublicDocsCache();

        // The API docs: /openapi/v1.json + the Scalar UI at /scalar (from eShop: no default font download, so nothing
        // is fetched from outside).
        app.MapOpenApi().WithPublicDocsCache();
        app.MapScalarApiReference(options => options.DefaultFonts = false).WithPublicDocsCache();
    }
}
