using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsGateway.Gateway.Teams;

// The bodies sent to Teams (Trouter / registrar / chatsvc). The field names are reverse engineered from the web
// version's traffic, and not a character of the JSON that is sent may change:
// the Web defaults (camelCase) turn the C# names into the ones on the wire, and those they cannot make (all lower case
// with hyphens) are pinned with JsonPropertyName.

/// <summary>The <c>tc</c> parameter of the Trouter connection URL.</summary>
internal sealed record TrouterClientInfo(string Cv, string Ua, string Hr, string V);

/// <summary>The <c>user.authenticate</c> event, sent once connected.</summary>
internal sealed record TrouterAuthenticate(string Name, TrouterAuthArgs[] Args);

internal sealed record TrouterAuthArgs(Dictionary<string, string> Headers);

/// <summary>The answer to <c>trouter.message_loss</c>: sends the other side's args back unchanged.</summary>
internal sealed record TrouterMessageLossAck(string Name, JsonElement Args);

/// <summary>The ack of a push; without it Trouter sends the push again.</summary>
internal sealed record TrouterPushAck(long Id, int Status, Dictionary<string, string> Headers, string Body);

/// <summary>The push registration at the registrar.</summary>
internal sealed record RegistrationRequest(
    TrouterClientDescription ClientDescription, string RegistrationId, string NodeId, RegistrationTransports Transports);

internal sealed record TrouterClientDescription(
    string AppId, string AesKey, string LanguageId, string Platform, string TemplateKey, string PlatformUIVersion, string ProductContext);

/// <summary>
/// What goes on the wire is a lower case <c>trouter</c>: the code used to say <c>TROUTER</c>, but
/// <c>JsonContent.Create</c>'s Web defaults (camelCase) made it lower case. Registration has always worked with that
/// value, so it stays.
/// </summary>
internal sealed record RegistrationTransports(TrouterTransport[] Trouter);

internal sealed record TrouterTransport(string Context, string Path, int Ttl);

/// <summary>
/// Sends a message to chatsvc (<c>Text</c> or <c>RichText/Html</c>); an edit has the same format. Without a quote there
/// is no <c>properties</c>.
/// An edit has no <c>clientmessageid</c>: without it the server keeps the original one (spike/FINDINGS.md, "Editing and
/// deleting your own messages"); whether another one would overwrite it is untested.
/// </summary>
internal sealed record ChatsvcSendRequest(
    string Content,
    [property: JsonPropertyName("messagetype")] string MessageType,
    [property: JsonPropertyName("contenttype")] string ContentType,
    [property: JsonPropertyName("clientmessageid"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientMessageId,
    [property: JsonPropertyName("imdisplayname")] string ImDisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatsvcSendProperties? Properties = null);

/// <summary>
/// A quoted reply: <c>qtdMsgs</c> is an array of <see cref="QuotedMessageRef"/> in a string. The content needs the
/// Reply blockquote too; with only one of them Teams does not treat it as a reply (spike/FINDINGS.md, "Sending").
/// </summary>
internal sealed record ChatsvcSendProperties(string QtdMsgs);

/// <summary>
/// <c>MessageId</c> is a string, as message ids are when read (the spike verified this form; what the server stores and
/// returns is a number).
/// </summary>
internal sealed record QuotedMessageRef(string MessageId, string Sender, long Time);

/// <summary>The response of <c>mt/beta/users/fetchShortProfile</c> (only the fields in use).</summary>
internal sealed record ShortProfiles(IReadOnlyList<ShortProfile>? Value);

internal sealed record ShortProfile(string? Mri, string? DisplayName);

/// <summary>The source-gen context of the Teams protocol bodies and the login cookies (Web defaults).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(TrouterClientInfo))]
[JsonSerializable(typeof(TrouterAuthenticate))]
[JsonSerializable(typeof(TrouterMessageLossAck))]
[JsonSerializable(typeof(TrouterPushAck))]
[JsonSerializable(typeof(RegistrationRequest))]
[JsonSerializable(typeof(ChatsvcSendRequest))]
[JsonSerializable(typeof(QuotedMessageRef[]))]
[JsonSerializable(typeof(List<LoginCookie>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(ShortProfiles))]
internal sealed partial class TeamsJsonContext : JsonSerializerContext;
