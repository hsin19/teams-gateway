# ADR 0015: API keys can be read-only and limited to chats

## Decision

- When an API key is created, what it can do can be limited in two independent ways. With neither given, it can do everything, as before:
  - `readOnly`: cannot send, edit, or delete messages.
  - `chats`: can only touch the listed chats (thread ids). Chat names are not accepted: a name can change, and may not be unique.
- Read-only is done with roles (ADR 0011): there is one more, `send`, which only a key that is not read-only has. The endpoints that send, edit, and delete, and MCP's `send_message`, require it. MCP does not even list the tools there is no permission for.
- The limit to chats is done with a claim on the principal, which `ChatAccess` evaluates. Every path that shows a chat's content has to be guarded:
  - `/v1/chats/{id}/…`: a filter on the route group, so endpoints added later are not missed; out of reach returns 403.
  - `/v1/chats`, MCP `list_chats`: only list what is within reach. When MCP finds a chat by its name, it also only compares within these, and the list of candidates does not leak the names of other chats.
  - `/v1/events`: without `chats` it is everything within reach; naming one out of reach returns 403 instead of silently filtering it out. An `afterMessage` that belongs to another chat is treated as if there were no such message: if it replayed from after that message, how much it replays would reveal whether it exists.
  - `/v1/messages/search`, MCP `search_messages`: only search what is within reach, and naming one out of reach is refused as well.
  - `/v1/webhooks`: a registration must name a `conversationId`, and it has to be within reach. The key does not have to be looked up again when delivering.
  - `/v1/messages/{id}/revisions`: out of reach is treated as not there (404).
- The limits cannot be changed once created: to change them, create a new key and revoke the old one.
- Every send, edit, and deletion is logged: which key, which chat, which message. The content is not logged.

## Background

- Before, any key could read every chat of the whole account and send as that account. When a key is given to an agent, the agent reads Teams messages other people wrote, which may contain instructions for it to follow (prompt injection). Whether it can send relied only on the agent's side turning off `send_message`, and the gateway had no line of defense.
- In Teams, the relay, an agent, and a program all send as the same account, and when something goes wrong there was no telling who sent it.
- The stored field is `ReadOnly` and not `CanSend`: existing keys are false after the upgrade, and behave as before.
- The limit to chats is computed from the principal and not put into `CurrentUser` separately: both REST handlers and MCP tools can get at the principal directly, and both use the same evaluation. MCP is stateless (the SDK's default) and verifies the key on every request, so there is no session that keeps using old permissions.

## Costs and caveats

- No `chat` claim means no limit. In case the list in the database is empty (creating a key prevents that), authentication gives a claim that matches no chat, so it does not turn into reaching everything. (Later reversed: a key without limits gets a claim at authentication that says "all" explicitly, and one that carries nothing reaches no chat at all. If a way to authenticate added later forgets to deal with it, the result is that it cannot be used, not that it sees everything.)
- `/v1/media` is not limited by `chats`: the URL does not tell which chat it belongs to. It takes the URL to fetch it, and the URL itself is in the message, so someone who cannot read that chat does not get it.
- `chats` is the list at the time the key was created, and chats joined later are not included automatically.
- Replace existing keys with limited ones yourself; the upgrade does not take permissions away from them.
