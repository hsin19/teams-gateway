using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsGateway.Gateway.Apis;

/// <summary>
/// The source-gen context of the gateway's own API types (not the wire contract), placed after
/// <c>ContractsJsonContext</c>.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CreateApiKeyRequest))]
[JsonSerializable(typeof(SubscribeRequest))]
[JsonSerializable(typeof(ImportedCookies))]
[JsonSerializable(typeof(AuthInfo))]
[JsonSerializable(typeof(TokenInfo))]
[JsonSerializable(typeof(CreatedApiKey))]
[JsonSerializable(typeof(IReadOnlyList<ApiKeyInfo>))]
[JsonSerializable(typeof(IReadOnlyList<SubscriptionInfo>))]
[JsonSerializable(typeof(SubscribedConversation))]
// Not a body, but the OpenAPI document needs a schema for the query parameter (limit of /v1/chats/{id}/messages).
[JsonSerializable(typeof(int?))]
internal sealed partial class GatewayJsonContext : JsonSerializerContext;
