# ADR 0013: Editing or deleting in Slack after sending to Teams: ask before syncing

## Decision

When a message sent from Slack to Teams (ADR 0012) is later edited or deleted in Slack, the relay answers with a confirmation only the sender can see, and only pressing it syncs to Teams. **Nothing is synced automatically**: Teams is the outward-facing side, and fixing a typo in passing should not change it directly.

### How it asks

| In Slack                   | Confirmation                                                                                          | Buttons                                                                       |
| -------------------------- | ----------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------- |
| A sent message was edited  | "Already sent to Teams. Update it there too?" plus a preview of the edit                              | **Update**: replaces the whole message in Teams; **Keep**: changes Slack only |
| A sent message was deleted | "Deleted here, but it's still in Teams. Delete it there too?" plus a preview from before the deletion | **Delete**: deletes the one in Teams; **Keep**: leaves it in Teams            |

- It only acts on channels that are relayed, people in `Relay:Slack:Senders`, and messages that were already sent to Teams (the bot put the sent emoji on them). An edit before pressing Send does not ask: pressing Send reads the latest version anyway.
- A confirmation that is not pressed is the same as Keep. Ephemeral messages are not kept, and when it is gone nothing was synced; to sync, edit once more.
- Choosing Keep for a deletion only puts the confirmation away: it stays in Teams, the one in Slack is gone, and it is not posted again at the top level (the reason is in "Background").
- The message is only read again when Update is pressed, so if it was edited again before confirming, the last version is sent. The @bot at the start is removed by the same rule as when sending. If nothing is left after removing it, nothing is changed; delete it instead.

### How it detects

- The relay subscribes to `message.channels` instead (the scope `channels:history` was there already): `app_mention` does not get deletions, and is not sure to be sent again for edits. Every message in the channel is delivered, and only `message_changed` / `message_deleted` are handled; the others do not even enter event deduplication.
- Edits: only a `message_changed` whose new version has `edited` and whose text differs from the old version counts. Without `edited`, Slack added something itself (a link preview and the like). The copy in the event is not sure to have the reactions, so the message is read again to see whether it was sent.
- Deletions: `message_deleted`. When a top-level message with replies is deleted, Slack sends a `message_changed` whose new version is a `tombstone`, which counts as a deletion too. When something happens in that thread later, Slack sends another `message_changed` (whose old version is a `tombstone` as well), and it does not ask again. A deleted message cannot be read any more, so all there is to go by is the copy from before the deletion in the event (author, whether it is in a thread, reactions). If that copy has no reactions, one that does not start with @bot was certainly never sent; if it does, look it up in Teams once, and only ask if it was sent.

### Syncing

- Which message it is in Teams: look in the chat through the gateway for the message's `clientMessageId` (= Slack `ts`, ADR 0012), the same way as when the outcome of sending is unknown. It is found after a relay restart too, and no other mapping has to be kept. The chat is decided by the same rules as when sending (the metadata of the thread's parent, or the one chat the channel maps to).
- If it was a quoted reply, an edit takes the quote from what the message in Teams quotes now, and does not derive it from the parent of the Slack thread: the parent may have been deleted in Slack already and cannot be traced back.
- The gateway gains two endpoints, which only edit / delete what the linked account sent:
  - `PUT /v1/chats/{id}/messages/{messageId}`: `text` or `html`, replaces the whole message. For a quoted reply, give `replyToId` again: an edit in Teams does not keep the original quote, and without it, it becomes an ordinary message. Returns 204; 404 if there is no such message, 409 if it is already deleted.
  - `DELETE /v1/chats/{id}/messages/{messageId}`: returns 204, also when it was deleted before; 404 if there is no such message.
  - The body of an edit has no `clientmessageid`: without it Teams keeps the original, and the relay can still tell later that the message came from Slack.
- Edits and deletions are safe to send again (the whole message is replaced, and deleting a deleted one succeeds too), so unlike sending there is no need to look first whether it arrived: with no connection or a 5xx, offer **Retry**. A 404 (`ApiError` "no such message") / 409 from the gateway means it is no longer in Teams, and it says so directly. For other 4xx (for example the gateway does not have these two endpoints yet, or never received the quoted message) a retry does not help either, and it only says that it was refused.

### Edits and deletions that are pushed back

- Teams pushes back what was synced. For one sent in a thread, the bot's message is updated in place as in Phase 1 (the old version goes into the thread as a record).
- When a message sent at the top level is edited in Teams, the bot normally posts "_Edited / Deleted in Teams_" in its thread (ADR 0012). Now it first looks at what the message in Slack is like: if it is already the same as what Teams pushed back, nothing is posted and the version is recorded. The same means: for a deletion, it is deleted in Slack too; for an edit, the message in Slack is converted to HTML by the rules for sending, and the visible text is compared with the content in Teams. What was synced from Slack is sure to be the same when it is pushed back, and the same edit sent again by the gateway after a relay restart is recognized too.
- When the message in Slack is already deleted and it was only edited in Teams, nothing is posted either: there is no place to post under a deleted message, and its author deleted it.

## Background

- ADR 0012 left this for "Later": editing or deleting in Slack after sending does not change Teams, and the relay does not see it. In actual use, the first thing anyone wanted to try was fixing a typo.
- Editing and deleting your own messages in Teams was tried in a spike first (`spike/edit_delete.py`, findings in `spike/FINDINGS.md`, "Editing and deleting your own messages"): `PUT` / `DELETE` on the message; `PUT` does not return the new version, and the id and `clientmessageid` do not change; a quoted reply without its quote given again becomes an ordinary message; editing a deleted one is a 403 `MessageAlreadyDeleted`, and one that does not exist is a 404. The push is always `MessageUpdate`, and the gateway recognized edits and deletions already.
- The confirmation is ephemeral again: the same way of working as sending, it stays in the conversation, and others cannot see it.
- How to recognize "did I change this myself" when it is pushed back:
  - The plan had been to record the message in memory before syncing and clear it when it is pushed back. But after a relay restart the gateway sends events again from the resume point, and when a synced edit is still in that range, it is not in memory and would be posted once too often. And when a `PUT` makes no visible change, the gateway does not push, and the record stays and swallows a later edit that was really made in Teams.
  - Instead, it compares with what Slack has now. The HTML Teams stores gains `\r\n` and `<tbody>`, so only the visible text is compared; both sides are converted from the same Slack message, so the comparison is reliable. A wrong result only posts one more note. This is also just what the note is meant for: if Slack already looks like that, there is nothing new to show.
- Why choosing Keep for a deletion does not post it again at the top level (as ADR 0012 planned under "Later"): what is posted again is new in Slack but belongs to an old Teams message. When the relay restarts, it decides where to resume from by the newest bot message in Slack, so it would send everything since that old message again, and post again whatever is beyond the range that is restored. Doing it would mean marking such posts in the metadata and carrying that all the way through the resume point and updating in place. All it buys is that "the sentence you deleted yourself can still be seen at the top level in Slack", so it is left out for now.

## Costs and caveats

- With `message.channels` subscribed, every message in the channel is delivered to the relay over Socket Mode. The relayed channels are not busy, and it drops them right away; look again with a busy channel. After changing the manifest, install it again.
- Private channels need `message.groups` subscribed separately (plus `groups:history`). All the channels relayed now are public, so it is not added. Sending relies on `app_mention` and still works in private channels; only edits and deletions do not ask.
- When something is pushed back, the message in Slack has to be read once (only when one sent at the top level is edited or deleted in Teams), and turning @someone into a name may need `users.info` too.
- A deleted message cannot be read, so the decision relies on the copy from before the deletion in the event. If that copy has no author, it is not handled (there is nobody to ask).
- An edit made after pressing Send, while still at ⏳ or ⚠️ (outcome unknown), does not ask: at that point it is not known whether it was delivered. Teams has the version from before the edit; to sync it, wait for 📤 and edit once more.
- Whether other people's messages can be edited was not checked (there is nobody else in the test chat). The relay only edits what it sent itself and never gets there.
- A message deleted in Slack with Keep chosen: when someone later quotes it or reacts to it in Teams, that does not connect back to Slack (the original is gone), and the quote falls back to being shown in quote formatting.
