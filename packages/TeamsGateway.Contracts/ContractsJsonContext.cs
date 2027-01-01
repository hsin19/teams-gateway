using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsGateway.Contracts;

/// <summary>
/// The System.Text.Json source-gen context of the wire DTOs (<see cref="JsonSerializerDefaults.Web"/>: camelCase,
/// case-insensitive when reading).
/// Services and clients both serialize these types through it: without reflection it is faster, and it is what makes
/// AOT possible later.
/// A service's own types go in its own context, joined with <c>TypeInfoResolverChain</c>.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ConversationDto))]
[JsonSerializable(typeof(IReadOnlyList<ConversationDto>))]
[JsonSerializable(typeof(MessageDto))]
[JsonSerializable(typeof(ReactionDto))]
[JsonSerializable(typeof(EventPayload))]
[JsonSerializable(typeof(IReadOnlyList<MessageDto>))]
[JsonSerializable(typeof(MessagePage))]
[JsonSerializable(typeof(SendMessageRequest))]
[JsonSerializable(typeof(SendMessageResult))]
[JsonSerializable(typeof(EditMessageRequest))]
[JsonSerializable(typeof(AuthStatusDto))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(MessageRevisionsDto))]
[JsonSerializable(typeof(CreateWebhookRequest))]
[JsonSerializable(typeof(WebhookDto))]
[JsonSerializable(typeof(IReadOnlyList<WebhookDto>))]
public sealed partial class ContractsJsonContext : JsonSerializerContext;
