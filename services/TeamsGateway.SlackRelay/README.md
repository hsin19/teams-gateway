# TeamsGateway.SlackRelay

Relays the messages of personal Teams into Slack, so that Slack alone is enough for daily use. It is a **subscriber** of the gateway: it only uses the public `/v1` API + an API key and never touches Teams' unofficial API.

Two directions:

- **Teams → Slack**: as a subscriber of `GET /v1/events` (SSE), it posts Teams messages into the matching Slack channel. After a disconnect it resumes with `Last-Event-ID` (the event's sequence number). When the relay itself restarts that number is gone, so it resumes after the last Teams message its own bot relayed to Slack (`afterMessage`; if nothing was relayed in the last 24 hours, it looks further back in the history). Nothing from the downtime is lost, and what is sent again is deduplicated by version. Limits: when nothing at all was ever relayed to Slack (for example the channel was just cleared), or that message's events are older than the gateway keeps them (see the [gateway README](../TeamsGateway.Gateway/README.md)), it can only start from now. Receiving nothing for 60 seconds (gateway heartbeats included) counts as a half-dead connection, and it reconnects.
- **Slack → Teams**: @bot at the start of a message → a confirmation only you can see → only pressing Send sends it through `POST /v1/chats/{id}/messages`, and reactions on that message show its state. Events come in through Socket Mode, which stays off without `Relay:Slack:AppToken`. How to use it is in "Sending from Slack to Teams" below, the design in [ADR 0012](../../docs/adr/0012-slack-to-teams-send.md).

## Slack app

The bot's app is defined in [`slack-app-manifest.yaml`](slack-app-manifest.yaml). Go to api.slack.com/apps → Create New App → From an app manifest and paste it to create the app. After Install, set the **Bot User OAuth Token** (`xoxb-…`) as `Relay__Slack__BotToken`. What each scope is for is in the manifest's comments; changed scopes only take effect after installing again.

Reactions: when someone in Teams adds / removes a reaction, the thread of that Slack message gets a line "_who_ reacted 👀" / "removed", and the bot also puts the same Slack emoji on the original message (and takes it off when the last person removes theirs), so the channel shows at a glance that someone reacted. A Slack message that was sent to Teams keeps its state reaction. If a Teams reaction maps to the same name, it only gets the line in the thread and is not mirrored, so that the state mark is not removed with it. The line's metadata carries the gateway's event sequence number (`teams_reaction`): resuming from the last message on Slack after a restart sends the reaction events since then again (reactions have no version to deduplicate by), so before posting, the relay reads that thread (`conversations.replies`, remembered in memory from then on) and does not post a sequence number that is already there. How reaction codes map is in `TeamsEmoji`; one without a matching Slack emoji only gets the line (with the original code). When a message arrives late (for example only filled in after the gateway slept), the reactions it already had are added right after it is posted. Needs `reactions:write`.

A relayed message carries metadata (`teams_relay`): the Teams message id (`teams_id`), the version (`version`), and the chat it is in (`chat`). A restart rebuilds the links from it, and a reply from Slack uses it to know where to send. Other apps in the same channel (such as an agent) can read it too (`include_all_metadata`). When the sender is the account linked to the gateway, it also has `from_self: true`: what is sent from Slack, another API key, or MCP is always pushed back as this account, and an agent reading the channel uses it to see that our side said it, instead of taking it for something new from the other side. The account comes from `accountMri` in the gateway's `/v1/status` (remembered once found); while the gateway has no token yet or cannot be reached, the message goes unmarked and the next one asks again. Updating in place (an edit) carries it as well.

Inline images in a message: the relay fetches them through the gateway's `/v1/media`, uploads them as Slack files (not shared to the channel), and places them in the same message with image blocks. If fetching or uploading fails, the text is still sent, with a note at the end of how many images could not be relayed. The `views/imgo` in a message is Teams' preview (at most 800px wide, recompressed as JPEG), so the relay fetches the original of the same image, `views/imgpsh_fullsize_anim`, and only falls back to the preview when it cannot be fetched or Slack cannot display its format. Some pasted images are only in the sender's OneDrive, and the attachment has no preview; for those the relay fetches the original through `/v1/media` with its `1drv.ms` share link. If that fails (for example the share is not public), it is listed as a link like other attachments.

When sending fails: if Slack is down (no connection, timeout, 5xx), the relay backs off and retries (at most 1 minute apart) until it is back and does not give up on the message: giving up could not be made good by a restart, while the gateway keeps the events for days. If Slack answers but keeps saying it has an error of its own (`internal_error` and the like), that message may be the cause, so the relay tries for at most 10 minutes from the first error, then gives up, logs an error, and does not hold up the ones behind it; time spent waiting for the connection before that does not count. A timeout may really have posted, so before retrying it first checks whether the message is in the channel or thread (recognized by metadata; the old version kept before an edit is `teams_archive`), and does not post it twice; if Slack is down during that check too, it waits until it can check. When the app has no permission to read the history it cannot check, and posts anyway. Being rate limited (`ratelimited`, about one message per second per channel, easily hit when catching up after sleep) does not count as an attempt: it waits as `Retry-After` says until it gets through, and the events behind it queue up. Errors that a retry cannot fix, such as a missing channel or permission, are logged as errors and given up right away. When updating in place for an edit is refused, the link table keeps the old version and does not act as if it had been updated.

## Sending from Slack to Teams

The channel is normally for discussion, and nothing is sent unless you ask; only a message that you explicitly asked for and confirmed is sent.

- **How to send**: @bot at the **start** of a message (for example `@teams-relay OK, see you tomorrow`). The relay answers with a confirmation only you can see: which Teams chat it goes to, a preview, and warnings (for example that attachments are not sent). Only **Send** sends it; **Cancel** puts it away. @bot in the middle of a sentence (talking about the bot itself) is ignored.
- **Where it goes**: in the thread of a Teams message its own bot relayed, it goes to that message's chat as a **quoted reply** to it. The same holds for a message sent from Slack (with 📤): sending in its thread is a quoted reply to it. What another Slack app relayed (such as a bot for local development) cannot be replied to from here. At the top level (or under a discussion in the channel), it is only sent when the channel maps to exactly one chat in Routes; with `DefaultChannel`, or a channel that maps to several chats, you cannot send at the top level, so send in the thread of the Teams message instead.
- **Content**: the message is only read when you press Send, so a typo fixed before confirming is sent as fixed. Slack formatting (bold, italic, strikethrough, code, links, lists, quotes, code blocks, emoji) is converted to Teams' HTML, and @someone becomes their name. Attachments and images are not sent.
- **Who can send**: the Slack user ids in `Relay:Slack:Senders`, and only messages they wrote themselves. It is sent as the Teams account linked to the gateway, so do not add people lightly.
- **State**: the bot puts ⏳ (sending) on the message → once Teams accepts it, that is replaced by the sent emoji (`Relay:Slack:SentEmoji`, default `outbox_tray` 📤). The fixed 📤 mark stays, so that deduplication still works after changing the setting or restarting. On failure it puts ⚠️, and the confirmation turns into the reason plus **Retry**. When the gateway gives no clear result, the relay first looks in the chat for whether the message arrived (from now back to when that Slack message was written). If it cannot finish looking, ⏳ stays, and Retry looks again before sending (Teams does not deduplicate the same message, so sending again right away could make two). After pressing Send the confirmation becomes "Sending to Teams…" with a **Check again**: press it when there is no result for a long time because the relay happened to restart; it looks in the chat first and then decides whether to send. If the confirmation is gone (ephemeral messages are not kept): no state reaction from the bot on the message means it was not sent, so @bot again. If it still has ⏳, or has ⚠️ (when the gateway did not respond, a message that was not found then can still appear later, and with the confirmation gone you cannot tell which it is), it may have been sent: look in Teams first, or wait and see whether it changes to 📤. Otherwise a new @bot is a new message that skips the check against sending twice, and there may be two.
- **When Teams pushes it back**: a message sent at the top level stands for the one in Teams and is not posted again. One sent in a thread is posted by the bot at the top level like any message (personal Teams has no threads, and only the top level shows the chat as it is in Teams); because it is a quoted reply, it is shown as "_name_ replied to <link>". When someone in Teams later quotes it or reacts to it, that connects back to the message in Slack.
- **When a message sent at the top level is edited in Teams**: the bot cannot change a message a person sent, so it posts "_Edited in Teams_" plus the new version in that message's thread (for a deletion, "_Deleted in Teams_"), and the original in Slack stays as it is. That line carries metadata (`teams_edit_note`: the Teams id and version), so when the gateway sends the same edit again after the relay restarts, it is recognized and not posted again.
- **Editing or deleting in Slack after sending** ([ADR 0013](../../docs/adr/0013-slack-edit-delete-sync.md)): nothing is synced automatically; the relay answers with a confirmation only you can see. For an edit it is "Already sent to Teams. Update it there too?" plus a preview of the new content: only **Update** replaces the whole message in Teams (a quoted reply gets its quote again), and **Keep** changes Slack only. For a deletion it is "Deleted here, but it's still in Teams. Delete it there too?": **Delete** deletes the one in Teams; **Keep** leaves it in Teams (the one in Slack is gone and is not posted again). Edits and deletions are safe to send again, and when there is no connection or the gateway has an error you get **Retry**. Teams pushes synced edits / deletions back: for a message sent at the top level that already looks like that in Slack (same content, or deleted in Slack too), "Edited / Deleted in Teams" is not posted, also when it is sent again after the relay restarts; for one sent in a thread, the bot's message is updated in place as usual. An edit before pressing Send does not ask (pressing Send reads the latest version anyway), and a confirmation you do not press counts as Keep. Private channels do not ask: the manifest does not subscribe to `message.groups`.

To turn it on (Socket Mode, interactivity, and the events and scopes it needs are all in the manifest):

1. Under Basic Information → App-Level Tokens, create a token with `connections:write` (`xapp-…`) and set it as `Relay__Slack__AppToken`.
2. Put the Slack user ids of the people who can send into `Relay__Slack__Senders__0`, `__1`…
3. To show a custom emoji for sent messages (for example `:teams-relay:` made from the relay's icon), upload it to Slack by hand first, then set `Relay__Slack__SentEmoji=teams-relay`. The fixed 📤 mark for deduplication still stays, and when Slack does not know the custom name only 📤 is used and a warning is logged.

## Settings

appsettings holds the complete defaults; secrets go in env (overriding with double underscores) or user-secrets.

| Setting                      | env                            | Description                                                                                                                                                                                     |
| ---------------------------- | ------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Relay:Source`               | `Relay__Source`                | Where events come from (`IEventSource`, ADR 0006): only `Sse` (default); another transport = one more implementation                                                                            |
| `Relay:Gateway:BaseUrl`      | `Relay__Gateway__BaseUrl`      | The gateway's address (default `http://localhost:5199`)                                                                                                                                         |
| `Relay:Gateway:ApiKey`       | `Relay__Gateway__ApiKey`       | The gateway's API key (created with the gateway's `POST /admin/api-keys`)                                                                                                                       |
| `Relay:Slack:BotToken`       | `Relay__Slack__BotToken`       | Slack bot token (`xoxb-…`, scopes in the manifest)                                                                                                                                              |
| `Relay:Slack:DefaultChannel` | `Relay__Slack__DefaultChannel` | The channel (channel id) for chats that match no Routes; not set = not relayed                                                                                                                  |
| `Relay:Slack:Routes`         | —                              | Routes `Teams chat → Slack channel` (list)                                                                                                                                                      |
| `Relay:Links:RetentionHours` | `Relay__Links__RetentionHours` | How far back the message links are restored from the Slack history at startup (default 24), for reply links / editing in place; the point to resume from after a restart is not limited by this |
| `Relay:Slack:AppToken`       | `Relay__Slack__AppToken`       | App-level token for Socket Mode (`xapp-…`, `connections:write`). Only when it is set is "Sending from Slack to Teams" on                                                                        |
| `Relay:Slack:Senders`        | `Relay__Slack__Senders__<i>`   | Slack user ids that can send from Slack to Teams (list); empty = nobody can                                                                                                                     |
| `Relay:Slack:SentEmoji`      | `Relay__Slack__SentEmoji`      | Name of the emoji the bot shows after sending to Teams (without colons, default `outbox_tray`; the fixed `outbox_tray` mark for deduplication stays)                                            |

**Channel strategy**: with `Routes`, only the Teams chats in the table are subscribed to, each relayed to its own channel. To put everything into one channel, set only `DefaultChannel` and leave Routes empty.

**Channels can only be given by id** (`C…`): apart from posting new messages, the Slack APIs for updating in place, reacting, and reading history only accept ids, and an id does not change when the channel is renamed. To check which id is which chat / channel, look at the log at startup: `Route: <Teams chat name> (<chat id>) → #<channel name> (<channel id>)`. The names come from the gateway's `/v1/chats` and Slack's `conversations.info` (needs `channels:read`); when they cannot be found only the ids are printed, and relaying is not affected. A chat in a route that is not in the account's chat list (a mistyped id, or the account is not in the chat) logs a warning.

Routes is a **list** and not a dict on purpose: Teams chat ids contain `:`, and as keys of a config dict they would be split by the .NET config's hierarchy separator. They are not secret but belong to one deployment, so they go in the gitignored `appsettings.Local.json` (loaded, not in the repository).

```jsonc
// appsettings.Local.json: two Teams chats, each with its own Slack channel
"Relay": {
  "Slack": {
    "Routes": [
      { "Chat": "19:aaa@thread.v2", "Channel": "C0ABC" },
      { "Chat": "19:bbb@thread.v2", "Channel": "C0DEF" }
    ]
  }
}
```

## Running

For development, start it together with the gateway through the AppHost (`aspire start` / `aspire run`, see the [root README](../../README.md)). The AppHost points `Relay__Gateway__BaseUrl` at the gateway by itself, and passes the other `Relay__*` settings in unchanged from the keys of the same name in `tools/TeamsGateway.AppHost/appsettings.Local.json` (their format is in the "Settings" table above and the root README). The relay only starts once the gateway's `/health` passes.

Locally, only relay into the Slack test channel (`docs/adr/0007`). Use another Slack app locally (with its own bot token; to test sending, also its app token): two Socket Mode connections of the same app take events from each other. The channel can be shared with production, because the relay only accepts metadata its own bot posted. `appsettings.Local.json` in the relay's directory is for the machine it is deployed on, so do not put one there locally: it is loaded last and would override the env the AppHost passes in.

To run it alone (without the AppHost), give the env yourself:

```
Relay__Gateway__ApiKey=tgw_… Relay__Slack__BotToken=xoxb-… Relay__Slack__DefaultChannel=C0ABC \
  dotnet run --project services/TeamsGateway.SlackRelay
```

## Native AOT

The production image is Native AOT (without the .NET runtime, which makes the image and its memory use much smaller); `dotnet run` / the AppHost on your machine still use JIT.
Code has to keep to AOT's limits: no reflection, all JSON through source generators (`SlackJsonContext`, `ContractsJsonContext`),
and binding of settings by the SDK's source generator. `TeamsGateway.SlackRelay` has `PublishAot` on, and the shared `ServiceDefaults` /
`Contracts` have `IsAotCompatible` on, so an ordinary build runs the AOT analysis and its warnings stop the build like any other.

Native code for Linux cannot be compiled on macOS. To build the image locally, write it to a file inside the AOT version of the SDK image and load that (`--platform` picks the architecture; on Apple Silicon `linux/amd64` is emulated and slower):

```
docker run --rm --platform linux/arm64 -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot \
  dotnet publish services/TeamsGateway.SlackRelay -t:PublishContainer -p:ContainerRuntimeIdentifier=linux-arm64 -p:ContainerArchiveOutputPath=/src/bin/relay.tar.gz
docker load -i bin/relay.tar.gz
```

## Health check

The relay is a worker. It opens HTTP (8080 in the container) only for these two endpoints and for `/version`, which answers with the version, and for nothing else:

| Endpoint  | Healthy when                                                                                                                                                                   | Used for                                                                                    |
| --------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------- |
| `/health` | The settings are complete (a BotToken and a channel) **and** it is connected to the gateway's event stream; with sending on (an AppToken), Socket Mode has to be connected too | Making sure the relay really relays and sends                                               |
| `/alive`  | The process responds                                                                                                                                                           | Only making sure it is alive (used by the release's smoke check, where there is no gateway) |

- Right after starting (still restoring links from Slack, not connected yet) and in the gaps while the gateway restarts or it reconnects, `/health` is Unhealthy. The response is only `Healthy` / `Unhealthy`, and the reason is in the log. So whatever probes it has to tolerate short failures, and only failing for a while in a row means trouble.
- When the connection is half dead (the gateway sleeps, a NAT drops it), it disconnects and reconnects after at most 60 seconds without a heartbeat, and `/health` turns Unhealthy along with it instead of answering Healthy forever.
- It does not look at the Slack Web API: a Slack outage is handled by retrying each message and does not mean the relay is broken. Socket Mode is different: without it nothing to send comes in, so it counts (Slack asks for a new connection regularly, and it is briefly Unhealthy during the switch).
- It does not look at the gateway's Teams login state: that is the gateway's business, and `AuthMonitor` alerts about it in Slack.

Log levels are as in the gateway: `Microsoft.*` / `System.*` / `Polly` only log warnings and above. Without a BotToken or any channel, the worker logs an error and does not start (it does not spin).
