# ADR 0016: Message search uses substring matching in the database, without an index

## Decision

- Search the messages the gateway has stored: `GET /v1/messages/search` and MCP `search_messages`. All the words, separated by spaces, have to occur; newest first; page back by message id.
- `MessageEvents` gains a column `SearchText`: the plain text a reader sees plus attachment names, without HTML tags and quotes; full-width letters and digits become half-width, English becomes lowercase, and whitespace is collapsed into one. The words of a query go through the same rules and are then matched as substrings (SQLite `instr`; translated by EF for Postgres), so both databases give the same results.
- No full-text or trigram index: scan by primary key from new to old, and stop when a page is full.
- It is computed and stored together when a message is received or edited. For what was stored before the column was added, `SearchTextBackfillService` fills it in in the background after startup: it has to parse HTML, which SQL cannot do, so it is not in the migration.
- At most 20 words at a time. Each word is one more level of condition in the query, and EF handles them recursively: when tried, 400 caused a stack overflow, which cannot be caught, and the whole gateway ended with it.
- It only searches current versions, not the old versions from before an edit; deleted ones are not listed.

## Background

- Messages and their edit history have always been stored, but apart from looking up the edit history of a single message, nothing could read them. Reading messages over MCP asks Teams live and can only page by time, so an agent looking for "who said what before" had to read page by page.
- Chinese is not split into words, and what people look for is often a word of two characters. `pg_trgm` (mentioned in ADR 0008) and SQLite FTS5's trigram both need three characters before they can use the index, and two characters scan everything just the same. Installing another extension and writing one version for each database would buy nothing.
- A direct scan was measured: in SQLite with 200,000 messages, each with 40 characters plus 1.8 KB of original JSON, finding nothing (which scans the whole table) takes about 120 ms. The chats a personal account subscribes to are still far from that amount.

## Costs and caveats

- The time is proportional to the number of messages. Add an index when it becomes noticeably slow (or narrow it down by time or chat first); the API does not have to change.
- It only covers subscribed chats, and messages since the stretch backfilled when subscribing. For earlier ones, page with `GET /v1/chats/{id}/messages`.
- At the first start after the upgrade, old messages may not be found until they have all been filled in.
- When the normalization rules change, what is stored has to be computed again: clear `SearchText` to null, and a restart fills it in again.
