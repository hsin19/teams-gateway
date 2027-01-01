# MCP

The gateway runs an MCP server of its own at `/mcp` (Streamable HTTP). Its tools: `list_chats`, `read_messages`, `search_messages`, `get_attachments`, `send_message`, `edit_message`, `delete_message`.
Any MCP client can connect with an API key. Why MCP and not a skill is in `docs/adr/0005`.

Create the API key with the gateway's `POST /admin/api-keys` (see the gateway README, "API key permissions"). If the agent does not need to send, create a `readOnly` key: the three tools that write (`send_message`, `edit_message`, `delete_message`) are not listed, and calling them anyway is refused. If you rely on the client's own block list instead, list all three.

## How to connect

Claude Code:

```bash
claude mcp add --transport http teams-gateway http://127.0.0.1:5199/mcp \
  --header "Authorization: Bearer tgw_..."
```

Claude Desktop / Cursor (MCP settings file):

```json
{
  "mcpServers": {
    "teams-gateway": {
      "type": "http",
      "url": "http://127.0.0.1:5199/mcp",
      "headers": { "Authorization": "Bearer tgw_..." }
    }
  }
}
```

## Tools

The `chat` parameter takes a thread id or a chat name. A name that matches more than one chat is an error that lists the candidates.

| Tool              | What it does                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ----------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `list_chats`      | Lists chats, one per line: `<thread id> \| <topic> \| last <time>`, the most recently active first, at most `limit` at a time (1–200, default 30). When there is a next page the last line gives an `offset`; pass it back as the `offset` parameter to go on. `query` filters by chat name                                                                                                                                                                                                                               |
| `read_messages`   | Reads the messages of a period in a log format (see below). `since` / `until` (from inclusive, to exclusive), `limit` (1–200, default 50, keeps the newest). With `ids` on, the sender is followed by `#<message id>`, which replying, editing, and deleting need                                                                                                                                                                                                                                                         |
| `search_messages` | Finds words in the messages the gateway has stored (separated by spaces, at most 20), newest first, one message per line with its message id. Can be limited by chat, sender, and time. When there are older ones it gives a `before`; pass it back to go on. Covers only subscribed chats, and only messages since the subscription                                                                                                                                                                                      |
| `get_attachments` | Opens the images and attachments of one message; take the message id from `[image #<id>]` / `[file: … #<id>]`. Images (inline + attached, including those that are only on OneDrive without a preview) come back as image content, at most 10 at a time. Text files (txt, csv, json, source code, and so on, UTF-8) come back as content, at most 5 files and 20,000 characters in total; of a longer one only the beginning. For other files only the name is listed, and when none can be opened the result is an error |
| `send_message`    | Sends a text message as the account linked to the gateway; `reply_to` with a message id makes it a quoted reply                                                                                                                                                                                                                                                                                                                                                                                                           |
| `edit_message`    | Replaces the text of a message the linked account sent. A quoted reply keeps its quote; formatting such as bold is not kept                                                                                                                                                                                                                                                                                                                                                                                               |
| `delete_message`  | Deletes a message the linked account sent; nobody in the chat can see it any more                                                                                                                                                                                                                                                                                                                                                                                                                                         |

The output of `read_messages` (for an LLM to read, not a stable contract; programs that want data use `/v1`):

```
# 19:example@thread.v2 | 4 messages | times in UTC+08:00
2026-01-02 06:58:12 阿姨 (edited): [re 大舅: "明天爬山六點公園門口集合"] 收到！
  我會帶水果過去
2026-01-02 07:30:00 阿嬤: [2 images #1767310200000] 早安 🌸 平安喜樂
2026-01-02 07:45:10 小明: [re 阿嬤: "早安 🌸 平安喜樂"] 阿嬤早安
2026-01-02 08:02:33 阿姨: [file: 滷肉飯食譜.pdf #1767312153000]
# more: until=2026-01-02T06:58:12.120+08:00
```

- In the order of sending, oldest first. The further lines of a message are indented by two spaces, so a new message always starts with a time. Of a quote only the first 60 characters are kept.
- The last line `# more:` is there only when the range holds older messages that were not returned. Call again with its `until` to page back.
- Times follow the `timezone` parameter, or the gateway's time zone setting when it is not given (see the [gateway README](../services/TeamsGateway.Gateway/README.md)). A UTC offset (such as `+08:00`) is recommended. `since` / `until` without an offset are read in that time zone too.
