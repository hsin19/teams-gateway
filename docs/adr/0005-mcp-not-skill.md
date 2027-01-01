# ADR 0005: MCP as the agent interface, not a skill

## Decision

The gateway runs an MCP server of its own (`/mcp`, Streamable HTTP) and offers reading / sending as MCP tools. There is **no** separate Claude skill.

## Why

- **These operations are pure functions, with no process that needs an LLM to step in.** A skill is worth having for "taking an LLM through a method / judgement"; list / read / send have nothing like that, and even "find a chat by its name" is resolved on the gateway's side as a function. Such things should be typed functions in the first place, and the guidance a skill adds would buy almost nothing.
- **MCP is a standard across vendors.** Any MCP client (Claude Code, Claude Desktop, Cursor, other agents) can connect; it is not tied to one.
- **Attaching it to the core is the cheapest.** The official `ModelContextProtocol.AspNetCore` (v2) opens `/mcp` on the same ASP.NET service, and the tools reuse `ChatsvcClient` directly: the same service and the same API key offer MCP + REST + SSE at once, without another script to maintain.

## Who uses which

| Interface            | For                                                                                                                                   | Nature                                                                                                                                                                                  |
| -------------------- | ------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **MCP `/mcp`**       | Agents (Claude Code / Desktop / Cursor…)                                                                                              | Request / response tools: list_chats / read_messages / send_message (later get_attachments was added, and the output became log-style plain text for an LLM to read, see `docs/mcp.md`) |
| **REST `/v1` + SSE** | Programs, long-running subscribers (real-time monitoring in the background), the Python client (deleted later; call the API directly) | Includes real-time events over a long-lived SSE connection                                                                                                                              |

MCP does not replace SSE: a long-lived real-time subscription still uses SSE + the Python client (deleted later; connect to SSE directly).

## Authentication

`/mcp` needs an API key just like `/v1` (an MCP client sends it in the `Authorization: Bearer tgw_...` header). The gateway reuses `ApiKeyService` in a middleware to verify it.
