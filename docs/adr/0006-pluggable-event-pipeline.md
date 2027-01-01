# ADR 0006: Abstract how events go in and out, with replaceable transport infra

## Decision

- **Producing events is separate from transporting them.** The gateway is only responsible for writing events reliably to an internal log. Where they go (SSE / webhook / message broker…) is a sink, which can be swapped, and there can be several at once.
- **Subscribers only depend on an abstract event source.** The relay receives events through `IEventSource`, and a setting decides whether SSE or a broker is behind it.
- Changing / adding a transport = one more sink or source implementation + a setting. Core logic such as change detection and relaying to Slack does not move.
- For now only build the abstraction and the existing implementations (SSE, webhook), without connecting any broker in advance. Kafka is used as the example below, to test whether the abstraction is good enough.
- Corrects the event bus of ADR 0002: the in-process bus is reduced to a "there are new events" notification, and reliability comes from the internal log + each sink's own cursor.

## Background

- Events are this service's most valuable output, and what is needed downstream will change: several consumers each with their own progress, replaying from the beginning (for example to relay to Slack again in a new format), feeding ES for history search. They suit different transports: SSE is good for light real-time use, a broker for several consumers and replay. It should not be tied to one of them.
- Where it is tied now:
  - gateway: sinks subscribe directly to the in-process `GatewayEventBus`, which drops the oldest when it is full. SSE notices the hole in the sequence numbers and goes back to the DB to fill it; a webhook has no cursor, so if an event is dropped or the other side happens to be down, it is gone. Adding another transport would have the same problem.
  - relay: `RelayWorker` handles the details of SSE itself (`lastId`, `resumeAfter` derived from the Slack history, reconnecting, backing off), so changing the transport means changing the worker.
- What can be replaced is the transport, not the gateway's DB: the gateway does change detection. Trouter / polling / reconcile see the same message again and again, and only comparing with the previous version tells whether it is a new message, an edit, or someone reacting. Polling fetches the last 15 minutes again every 20 seconds, and passing that on without deduplication would be very noisy. The DB stays as the state to compare with + the internal log.

## gateway: internal log + each sink's own cursor

```
Trouter / polling / backfill
        │  in the same transaction as the message
        ▼
  PublishedEvents (internal log, Seq = offset)
        │  the bus only says "there are new ones"
        ├─ SSE endpoint  cursor on the client (Last-Event-ID)
        ├─ webhook sink  cursor in the DB
        └─ broker sink   cursor in the DB (e.g. Kafka, added only when needed)
```

- Every sink has the same interface: read a batch on from its own cursor → send → move the cursor only on success. A setting decides which are on (for example `Gateway:Sinks:<name>:Enabled`).
- The pruner only removes events that "every enabled sink has sent" and that are past the retention days: nothing is lost even if something downstream is down for days.
- Webhooks move onto this and become reliable along the way (retries on failure, no longer dropped).

## relay: `IEventSource`

```
RelayWorker ── IEventSource ──┬─ SseEventSource     (Last-Event-ID / afterMessage)
                              └─ broker source      (e.g. Kafka consumer group, added only when needed)
```

- `lastId`, `resumeAfter`, reconnecting, and backing off move from `RelayWorker` into the source. (Later the worker computes `resumeAfter` and passes it in when it calls `ReadAsync`: it looks at the worker's state, which the source should not depend on.)
- The interface is just `IAsyncEnumerable`, with the agreement "taking the next one = the previous one is done": that is when the SSE source updates `lastId` and a broker source commits. The worker handles them one by one already and does not change. (Later it got one more property, `Connected`, for the relay's `/health`; a broker source also has to report whether it is connected, see the relay README, "Health check".)
- Switched by a setting: `Relay:Source = Sse | …`.

## Event contract: independent of the transport

For the abstraction to allow other infra, the contract can only promise what every transport can do:

- **All kinds of event are in one ordered stream** (messages, edits, deletions, reactions), told apart by `kind`; an unknown `kind` is skipped. A reaction has to be in the same stream as its message, or the order cannot be guaranteed.
- **Order is only guaranteed within one chat, and the partition key = `conversationId`.** A consumer cannot rely on the order across chats. SSE happens to be ordered globally now, but a partitioned broker cannot do that, and this is the least that lets one be connected. (The order within a chat is the order of writing to the log, not necessarily of sending: if Trouter pushes a new message while the gap after a sleep is being backfilled, the new one gets its sequence number before the older ones in the gap. A consumer that wants the order of sending looks at `time`.)
- **Deduplication / cursors are kept per chat.** For example a reaction event has no version, and sending it again would add another "reacted" in Slack, so it has to be deduplicated by seq. What to remember is "the seq handled so far in each chat", not just the global maximum: once partitioned, the global maximum would treat events of other chats that were not handled yet as handled. (The relay's SSE source does not follow this for now: after a restart it uses the newest relayed Teams message in Slack as a global `afterMessage` to resume from, which works because SSE happens to be ordered globally. With a partitioned broker source it has to change to per chat.)
- **One content, and each transport decides where to put it**: `seq`, `kind`, `conversationId`, `schemaVersion` + payload. SSE puts them in `id` / `event` / `data`.
- **The payload carries Teams' original JSON**: the DTO is a selection of fields, and when replaying in a new format later, the fields the new logic needs may not be in it.

## Example: connecting Kafka

Testing the abstraction above: connecting Kafka takes only one sink and one source, and the contract does not change.

- **Mapping**: the sink sends to one topic (for example `teams.events`) in the order of seq, with key = `conversationId` and `kind` / `seq` / `schemaVersion` in headers. The source uses a consumer group and commits the offset of the previous one when "taking the next one".
- **Why one topic, keyed by chat**:
  - Kafka only guarantees order within one partition. With reactions in another topic, a reaction could arrive first and find no message to attach to.
  - Not one topic per chat: the order is guaranteed just the same, but every newly subscribed chat would need a topic created and permissions granted.
  - Not `messageId` as the key: it would lose the order between messages in the same chat (the order shown in Slack, a reply ending up before what it replies to).
- **To settle first when implementing**:
  - Choose the number of partitions at the start: adding partitions later maps keys to other partitions, and the order is mixed up during the switch.
  - The producer sends in the order of seq with the idempotent producer on, so that retries do not mix up the order.
  - Retention has to be long enough to replay from the beginning; no compaction (it only keeps the last one per key, and the old versions would be gone).
  - The schema format (JSON + `schemaVersion`, or Avro / Protobuf + Schema Registry), and ACLs (the content is group chats, so who can read it has to be controlled).
  - When the gateway cannot reach the broker (for example asleep or offline), events stay in the internal log first and are sent once it is back.
- **What another transport does not decouple either**:
  - Images still have to be fetched with the login through the gateway's `/v1/media`. Whether they can still be fetched when replaying has to be judged separately; keep a copy if necessary.
  - Replaying to Slack: a new group reading from the beginning would send every message again, so send to a new channel, or use the Teams id ↔ Slack ts mapping for `chat.update`. Slack allows about one message per second per channel, so a large amount takes a while.

## Not chosen: a forwarding service outside the gateway (SSE → broker)

The advantage is that the gateway does not change at all. But it is one more program to deploy and monitor, which has to find a place for its own cursor. And the gateway does not know about it: if it is down longer than the retention days (default 7 days), that stretch is removed by the pruner and cannot be recovered. The mechanism for reliability is in the gateway already, and putting it outside means building it again.

## Order

1. gateway: internal log + a cursor for each sink, and move webhooks onto it.
2. relay: extract `IEventSource`, and move SSE into it first.
3. Add a sink / source for a broker (such as Kafka) only when needed.

## Implementation (2026-10-23, 1 and 2 done)

- The bus only carries a notification with "the newest sequence number", and notifications are merged. SSE and the sinks always read from `PublishedEvents` when woken, and the part that "drops events when the queue is full and goes back to the DB when it sees a hole in the sequence numbers" is gone.
- The sink interface is `IEventSink` (`OldestPendingAsync` lets the pruner work out the sequence number that cannot be removed yet). A webhook's cursor is kept in each `WebhookSubscription` (`DeliveredSeq`): a target that is down only holds up itself, not the other webhooks. A registration starts from the newest sequence number at that moment.
- An added decision: a webhook that is further behind than `EventRetentionDays` and still cannot be delivered is disabled. "Nothing is lost even if something downstream is down for days" is limited to the retention days, so that one dead target does not make the log grow forever.
- Contract: `schemaVersion` and `raw` (Teams' original message JSON) are added to the event payload (SSE's `data`, the webhook's body), and the DTO types do not change. Webhooks also have the headers `X-TeamsGateway-Seq` and `X-TeamsGateway-Schema-Version`, and the log records a `SchemaVersion` column too.
- relay: `SseEventSource` takes in resuming with `Last-Event-ID` and `afterMessage`, reconnecting, and backing off; `Relay:Source` only has `Sse` for now. The worker does not rely on the order across chats (messages are deduplicated by version, reactions by sequence number).
