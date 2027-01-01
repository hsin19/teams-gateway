using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace TeamsGateway.Gateway.Auth;

/// <summary>
/// Authentication and authorization (ADR 0011): each scheme only knows its own header and says who it is; endpoints
/// only ask for a role (<see cref="GatewayRoles"/>).
/// </summary>
public static class AuthExtensions
{
    public static void AddGatewayAuth(this IHostApplicationBuilder builder)
    {
        var access = builder.Configuration.GetSection("Gateway:CloudflareAccess").Get<CloudflareAccessSettings>();
        CloudflareAccess.EnsureValid(access);

        var cloudflareAccess = !string.IsNullOrWhiteSpace(access?.Issuer);

        // One identity per request: the header it has decides the scheme (with two of them, only the first in this
        // order counts).
        var authentication = builder.Services.AddAuthentication(AuthSchemes.Default)
            .AddPolicyScheme(AuthSchemes.Default, null, options => options.ForwardDefaultSelector = context =>
                cloudflareAccess && context.Request.Headers.ContainsKey(CloudflareAccess.HeaderName) ? AuthSchemes.CloudflareAccess
                : context.Request.Headers.ContainsKey(AdminTokenAuthenticationHandler.HeaderName) ? AuthSchemes.AdminToken
                : AuthSchemes.ApiKey)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null)
            .AddScheme<AuthenticationSchemeOptions, AdminTokenAuthenticationHandler>(AuthSchemes.AdminToken, null);
        if (cloudflareAccess)
        {
            authentication.AddJwtBearer(AuthSchemes.CloudflareAccess);
            builder.Services.AddOptions<JwtBearerOptions>(AuthSchemes.CloudflareAccess)
                .Configure<IHttpClientFactory>((options, http) => CloudflareAccess.Configure(options, access!, http));
            builder.Services.AddHttpClient(CloudflareAccess.HttpClientName);
        }

        builder.Services.AddSingleton<ApiKeyService>();
        builder.Services.AddSingleton<SendAudit>();
        builder.Services.AddSingleton<IRoleDirectory, ConfiguredRoleDirectory>();
        builder.Services.AddScoped<CurrentUser>();
        builder.Services.AddScoped<IAuthorizationHandler, RoleRequirementHandler>();

        // A policy only asks for a role. No identity is a 401, an identity without the role a 403.
        var authorization = builder.Services.AddAuthorizationBuilder();
        foreach (var role in new[] { GatewayRoles.Admin, GatewayRoles.Api, GatewayRoles.Send })
            authorization.AddPolicy(role, policy => policy.AddRequirements(new RoleRequirement(role)));
    }

    /// <summary>Authentication → puts this request's user in <see cref="CurrentUser"/> → authorization.</summary>
    public static void UseGatewayAuth(this WebApplication app)
    {
        app.UseAuthentication();
        app.Use((context, next) =>
        {
            context.RequestServices.GetRequiredService<CurrentUser>().Set(context.User, context.RequestAborted);
            return next(context);
        });
        app.UseAuthorization();
    }
}
