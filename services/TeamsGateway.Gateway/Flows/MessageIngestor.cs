using Microsoft.EntityFrameworkCore;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.Flows;

public enum IngestResult { Inserted, Updated, Unchanged }

/// <summary>
/// Upserts a message into the database (shared by Trouter's live pushes, backfill and slow updates).
/// The primary key is the Teams message id; the same id with a higher version = edited / deleted → updates the content
/// and the marks. Only live ones are published.
/// A published event is recorded in the internal log (<see cref="PublishedEvent"/>) in the same transaction as the
/// message, and only after the commit is the bus told that there is a new event; SSE and every sink read from the log
/// (ADR 0006). When the version goes up, the reactions are compared too, and a reaction event is published when someone
/// added / removed one;
/// reactions a new message already has when it arrives are published after it, as if they were just added.
/// </summary>
public sealed class MessageIngestor(IDbContextFactory<GatewayDbContext> factory, GatewayEventBus bus, IPeopleDirectory? people = null)
{
    // Trouter, polling, slow updates and backfill can all write the same message at once (query, then insert → a
    // primary key conflict, or an edit's revision twice), so writes go one at a time.
    // The volume is small, so serializing costs nothing. It also guarantees that event numbers follow the commit order,
    // which reading by cursor (ADR 0006) relies on: Postgres assigns the number at INSERT, so with two transactions at
    // once the lower number may be committed later, and whoever reads by cursor would skip it. That is why
    // PublishedEvents may only be written under this lock (ADR 0008).
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task<bool> IsSubscribedAsync(string conversationId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Conversations.AnyAsync(c => c.Id == conversationId && c.Subscribed, ct);
    }

    public async Task<IngestResult> UpsertAsync(MessageDto dto, string rawJson, bool publish, CancellationToken ct)
    {
        var names = publish ? await PrefetchReactorNamesAsync(dto, rawJson, ct) : NoNames;
        await _writeGate.WaitAsync(ct);
        try
        {
            return await UpsertCoreAsync(dto, rawJson, publish, names, ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static readonly IReadOnlyDictionary<string, string?> NoNames = new Dictionary<string, string?>();

    /// <summary>
    /// Works out the change of reactions once from the version the database has now, to look up the names of those who
    /// reacted. It is only a lookup in advance: the real comparison is done again inside the lock, against what is
    /// there at the time of writing, and people who only turn up then (another source wrote a newer version during the
    /// lookup) are looked up in the database only, not in Teams.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string?>> PrefetchReactorNamesAsync(MessageDto dto, string rawJson, CancellationToken ct)
    {
        Dictionary<string, string?> names;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var stored = await db.MessageEvents.Where(m => m.Id == dto.Id).Select(m => new { m.Version, m.RawJson }).FirstOrDefaultAsync(ct);
            if (stored is not null && dto.Version <= stored.Version)
                return NoNames; // the same version or older, which is skipped inside the lock
            var changes = DiffReactions(ChatsvcClient.ParseReactions(stored?.RawJson ?? "{}"), ChatsvcClient.ParseReactions(rawJson), DateTimeOffset.UtcNow);
            if (changes.Count == 0)
                return NoNames;
            names = await StoredNamesAsync(db, changes.Select(c => c.Mri).Distinct(), ct);
        }

        // Someone who never spoke in a subscribed group (only reacted) is looked up in Teams; close the database
        // connection first, rather than hold it while waiting.
        var unknown = names.Where(n => n.Value is null).Select(n => n.Key).ToList();
        if (unknown.Count > 0 && people is not null)
            foreach (var (mri, name) in await people.DisplayNamesAsync(unknown, ct))
                names[mri] = name;
        return names;
    }

    private async Task<IngestResult> UpsertCoreAsync(
        MessageDto dto, string rawJson, bool publish, IReadOnlyDictionary<string, string?> names, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.MessageEvents.FindAsync([dto.Id], ct);
        var outgoing = new List<PublishedEvent>();

        IngestResult result;
        if (existing is null)
        {
            db.MessageEvents.Add(new MessageEvent
            {
                Id = dto.Id,
                ConversationId = dto.ConversationId,
                SenderMri = dto.From,
                SenderName = dto.FromName,
                MessageType = dto.Type,
                Content = dto.Content,
                SequenceId = dto.SequenceId,
                Version = dto.Version,
                Edited = dto.Edited,
                Deleted = dto.Deleted,
                ComposeTime = dto.Time,
                ReceivedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RawJson = rawJson,
                SearchText = StoredMessages.SearchTextOf(dto),
            });
            if (publish)
            {
                var conv = await db.Conversations.FindAsync([dto.ConversationId], ct);
                if (conv is not null)
                {
                    conv.LastMessageId = dto.Id;
                    conv.UpdatedAt = DateTimeOffset.UtcNow;
                }
                outgoing.Add(Record(db, new GatewayEvent(dto), rawJson));
                foreach (var reaction in await ReactionChangesAsync(db, beforeJson: "{}", rawJson, dto, names, ct))
                    outgoing.Add(Record(db, new GatewayEvent(reaction), rawJson));
            }
            result = IngestResult.Inserted;
        }
        else if (dto.Version <= existing.Version)
        {
            return IngestResult.Unchanged; // the same version or older (sent again)
        }
        else
        {
            // Reactions: compare who added / removed what between the two versions (Teams raises the version for a
            // reaction too).
            var reactions = publish ? await ReactionChangesAsync(db, existing.RawJson, rawJson, dto, names, ct) : [];

            if (SameVisible(existing, dto))
            {
                // Nothing visible changed (someone only reacted, for example): just keep the version / original JSON
                // current, so that later comparisons are right.
                existing.Version = dto.Version;
                existing.Edited = dto.Edited;
                existing.RawJson = rawJson;
                result = IngestResult.Unchanged;
            }
            else
            {
                // Edited / deleted: keep the old version first, then update to the newest.
                db.MessageRevisions.Add(new MessageRevision
                {
                    MessageId = existing.Id,
                    Version = existing.Version,
                    Content = existing.Content,
                    RawJson = existing.RawJson,
                    SupersededAt = DateTimeOffset.UtcNow,
                });
                existing.Content = dto.Content;
                existing.MessageType = dto.Type;
                existing.Version = dto.Version;
                existing.Edited = dto.Edited;
                existing.Deleted = dto.Deleted;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                existing.RawJson = rawJson;
                existing.SearchText = StoredMessages.SearchTextOf(dto);
                if (publish)
                    outgoing.Add(Record(db, new GatewayEvent(dto), rawJson));
                result = IngestResult.Updated;
            }
            foreach (var reaction in reactions)
                outgoing.Add(Record(db, new GatewayEvent(reaction), rawJson));
        }

        await db.SaveChangesAsync(ct);
        if (outgoing.Count > 0)
            bus.Notify(outgoing[^1].Seq);
        return result;
    }

    /// <summary>The visible parts (content, type, deletion, attachments) are the same.</summary>
    private static bool SameVisible(MessageEvent stored, MessageDto incoming) =>
        stored.Content == incoming.Content
        && stored.MessageType == incoming.Type
        && stored.Deleted == incoming.Deleted
        && (ChatsvcClient.ParseAttachments(stored.RawJson) ?? []).SequenceEqual(incoming.Attachments ?? []);

    /// <summary>
    /// The reactions that changed between the two versions. The names of those who reacted come from
    /// <paramref name="prefetched"/>, looked up outside the lock;
    /// those not looked up in advance (the state changed during the lookup) are only looked up in the database, never
    /// in Teams inside the lock.
    /// </summary>
    private async Task<List<ReactionDto>> ReactionChangesAsync(
        GatewayDbContext db, string beforeJson, string afterJson, MessageDto dto, IReadOnlyDictionary<string, string?> prefetched, CancellationToken ct)
    {
        var changes = DiffReactions(ChatsvcClient.ParseReactions(beforeJson), ChatsvcClient.ParseReactions(afterJson), DateTimeOffset.UtcNow);
        if (changes.Count == 0)
            return [];

        var missing = changes.Select(c => c.Mri).Distinct().Where(mri => !prefetched.ContainsKey(mri)).ToList();
        var names = missing.Count == 0 ? prefetched : await StoredNamesAsync(db, missing, ct);
        return changes
            .Select(c => new ReactionDto(dto.Id, dto.ConversationId, c.Emoji, c.Mri,
                prefetched.TryGetValue(c.Mri, out var name) ? name : names.GetValueOrDefault(c.Mri), c.Added, c.Time, c.Count))
            .ToList();
    }

    /// <summary>
    /// Everyone's display name on their latest message in the database; null for someone who never spoke.
    /// </summary>
    private static async Task<Dictionary<string, string?>> StoredNamesAsync(GatewayDbContext db, IEnumerable<string> mris, CancellationToken ct)
    {
        var names = new Dictionary<string, string?>();
        foreach (var mri in mris)
            names[mri] = await LatestSenderNameQuery(db, mri).FirstOrDefaultAsync(ct);
        return names;
    }

    /// <summary>
    /// Someone's display name on their latest message (newest first). <c>MessageEvents</c> is never cleaned up, so this
    /// has to use the index.
    /// </summary>
    internal static IQueryable<string?> LatestSenderNameQuery(GatewayDbContext db, string mri) =>
        db.MessageEvents
            .Where(m => m.SenderMri == mri && m.SenderName != null)
            .OrderByDescending(m => m.ReceivedAt)
            .Select(m => m.SenderName);

    internal readonly record struct ReactionChange(string Emoji, string Mri, bool Added, DateTimeOffset Time, int Count);

    /// <summary>
    /// Who added and who removed which reaction, by time. Adding uses the time Teams recorded; Teams keeps no record of
    /// a removal, so that uses <paramref name="now"/>.
    /// <see cref="ReactionChange.Count"/> is how many people still have that reaction on it after the change.
    /// </summary>
    internal static List<ReactionChange> DiffReactions(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> before,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> after,
        DateTimeOffset now)
    {
        var none = new Dictionary<string, DateTimeOffset>();
        var changes = new List<ReactionChange>();
        foreach (var emoji in before.Keys.Union(after.Keys))
        {
            var was = before.GetValueOrDefault(emoji) ?? none;
            var isNow = after.GetValueOrDefault(emoji) ?? none;
            foreach (var (mri, time) in isNow)
                if (!was.ContainsKey(mri))
                    changes.Add(new ReactionChange(emoji, mri, Added: true, time, isNow.Count));
            foreach (var mri in was.Keys)
                if (!isNow.ContainsKey(mri))
                    changes.Add(new ReactionChange(emoji, mri, Added: false, now, isNow.Count));
        }
        return changes.OrderBy(c => c.Time).ThenBy(c => c.Emoji, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Adds an event to publish to the internal log (in the same transaction as the message);
    /// <see cref="PublishedEvent.Seq"/> only has a value after SaveChanges.
    /// </summary>
    private static PublishedEvent Record(GatewayDbContext db, GatewayEvent evt, string rawJson)
    {
        var row = new PublishedEvent
        {
            Kind = evt.Kind,
            MessageId = evt.MessageId,
            ConversationId = evt.ConversationId,
            Payload = EventLog.Payload(evt, rawJson),
            SchemaVersion = EventSchema.Version,
            PublishedAt = DateTimeOffset.UtcNow,
        };
        db.PublishedEvents.Add(row);
        return row;
    }
}
