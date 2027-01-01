using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.Events;

/// <summary>
/// The internal event log (<c>PublishedEvents</c>, ADR 0006). <see cref="PublishedEvent.Seq"/> is the offset:
/// an SSE cursor is at the client (<c>Last-Event-ID</c>), each sink's cursor is in the database, and all of them read
/// on from here.
/// </summary>
public static class EventLog
{
    /// <summary>
    /// The events with a number above <paramref name="after"/>, oldest first, at most <paramref name="limit"/>.
    /// </summary>
    public static async Task<IReadOnlyList<PublishedEvent>> ReadAfterAsync(
        IDbContextFactory<GatewayDbContext> factory, long after, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.PublishedEvents.Where(e => e.Seq > after).OrderBy(e => e.Seq).Take(limit).AsNoTracking().ToListAsync(ct);
    }

    /// <summary>The newest number so far; 0 for an empty log.</summary>
    public static async Task<long> MaxSeqAsync(IDbContextFactory<GatewayDbContext> factory, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.PublishedEvents.MaxAsync(e => (long?)e.Seq, ct) ?? 0;
    }

    /// <summary>
    /// An event's payload (the event contract of ADR 0006): the DTO's fields, plus <c>schemaVersion</c> and <c>raw</c>
    /// (the original Teams message JSON).
    /// With raw, a later replay with new logic can get at fields the DTO did not pick; it only adds fields, so a
    /// consumer that parses it as the DTO is not affected.
    /// </summary>
    public static string Payload(GatewayEvent evt, string rawJson)
    {
        var payload = JsonNode.Parse(evt.ToJson())!.AsObject();
        payload["schemaVersion"] = EventSchema.Version;
        payload["raw"] = ParseRaw(rawJson);
        return payload.ToJsonString();
    }

    private static JsonNode? ParseRaw(string rawJson)
    {
        try
        {
            return JsonNode.Parse(rawJson);
        }
        catch (JsonException)
        {
            return null; // not valid JSON: leave it out and still publish the event
        }
    }
}
