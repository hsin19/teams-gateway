using System.Net;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Auth;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;

namespace TeamsGateway.Gateway.Apis;

/// <summary>
/// <c>/v1/webhooks</c>: subscribers register webhooks, and the gateway POSTs new events that match to them (with an
/// HMAC signature, and again when it fails, see <see cref="WebhookSink"/>). Needs an API key.
/// </summary>
public static class WebhooksApi
{
    public static void MapWebhooksApi(this IEndpointRouteBuilder app)
    {
        // A webhook belongs to the API key that created it (and stops working when the key is revoked), so these calls
        // need an API key.
        var group = app.MapGroup("/v1/webhooks").RequireAuthorization(GatewayRoles.Api).WithTags("Webhooks");

        group.MapPost("", async Task<Results<Ok<WebhookDto>, BadRequest<ApiError>>> (
            CreateWebhookRequest body, CurrentUser user, IDbContextFactory<GatewayDbContext> factory, IOptions<GatewayOptions> options,
            WebhookSecretProtector secrets, CancellationToken ct) =>
        {
            if (!Uri.TryCreate(body.TargetUrl, UriKind.Absolute, out var target) || !WebhookTargetGuard.IsAllowedScheme(target))
                return TypedResults.BadRequest(new ApiError("targetUrl must be an absolute http(s) URL"));
            // Stop an IP written directly in the URL here, for early feedback; a host name is only checked when
            // connecting to deliver (see WebhookTargetGuard).
            if (IPAddress.TryParse(target.IdnHost, out var ip) && !WebhookTargetGuard.IsAllowedAddress(ip, options.Value.WebhookAllowPrivateNetworks))
                return TypedResults.BadRequest(new ApiError("targetUrl must not point at a private, loopback or link-local address"));

            if (user.ApiKeyId is not { } apiKeyId)
                return TypedResults.BadRequest(new ApiError("Webhooks belong to an API key: call this with an API key"));
            // A key limited to some chats (ADR 0015): delivery only looks at the webhook's own chat, so registering has
            // to name one, and one the key can touch.
            var access = ChatAccess.Of(user.Principal);
            if (access.Restricted && (string.IsNullOrWhiteSpace(body.ConversationId) || !access.Allows(body.ConversationId)))
                return TypedResults.BadRequest(new ApiError("This API key is limited to certain chats: set conversationId to one of them"));
            await using var db = await factory.CreateDbContextAsync(ct);
            var hook = new WebhookSubscription
            {
                Id = Guid.NewGuid(),
                ApiKeyId = apiKeyId,
                ConversationId = string.IsNullOrWhiteSpace(body.ConversationId) ? null : body.ConversationId,
                TargetUrl = body.TargetUrl,
                Secret = secrets.Protect(body.Secret), // encrypted before it is stored
                Active = true,
                CreatedAt = DateTimeOffset.UtcNow,
                DeliveredSeq = await EventLog.MaxSeqAsync(factory, ct), // only events after the registration
            };
            db.WebhookSubscriptions.Add(hook);
            await db.SaveChangesAsync(ct);
            return TypedResults.Ok(View(hook));
        })
        .WithSummary("Register a webhook")
        .WithDescription(
            "The gateway POSTs each matching new event to `targetUrl` (the body is the SSE `data`) with the headers `X-TeamsGateway-Event`, "
            + "`X-TeamsGateway-Seq` (the event sequence number; failed deliveries are retried, so dedupe on it) and `X-TeamsGateway-Schema-Version`, "
            + "plus `X-TeamsGateway-Signature: sha256=<hmac>` when a secret is set. Only events after registration are delivered; "
            + "omit `conversationId` for all subscribed chats.");

        group.MapGet("", async (CurrentUser user, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var hooks = await db.WebhookSubscriptions.Where(w => w.ApiKeyId == user.ApiKeyId).ToListAsync(ct);
            return TypedResults.Ok<IReadOnlyList<WebhookDto>>(hooks.Select(View).ToList());
        })
        .WithSummary("List the webhooks this API key registered");

        group.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound>> (Guid id, CurrentUser user, IDbContextFactory<GatewayDbContext> factory, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var hook = await db.WebhookSubscriptions.FirstOrDefaultAsync(w => w.Id == id && w.ApiKeyId == user.ApiKeyId, ct);
            if (hook is null)
                return TypedResults.NotFound();
            db.WebhookSubscriptions.Remove(hook);
            await db.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        })
        .WithSummary("Delete a webhook");
    }

    private static WebhookDto View(WebhookSubscription w) =>
        new(w.Id, w.ConversationId, w.TargetUrl, HasSecret: !string.IsNullOrEmpty(w.Secret), w.Active, w.CreatedAt);
}
