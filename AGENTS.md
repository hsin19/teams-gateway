# AGENTS.md

Personal Teams (teams.live.com) → HTTP / SSE gateway, plus a relay that carries messages into Slack; .NET 11 + Aspire. The components are in [`README.md`](README.md), the design decisions in [`docs/adr/`](docs/adr/).

Most rules about how to write things are checks already: `task check` runs everything CI does (see `Taskfile.yml`). Do what the failure message says; this file only has what no check can catch.

## Commands

```
task check:slim                                     # after every change: checks and tests at the same time (the Postgres tests need Docker)
task check                                          # before a pull request: everything CI runs. E2E sends real messages and is left out, so it is the same as check:slim
task fix                                            # no formatting by hand: C# follows .editorconfig, the rest is as in every repository (hsin19/repolint)
task test:gateway -- --filter-method '*Reaction*'   # run only a few tests of one group; task --list shows them all
```

## Safety

- `tests/TeamsGateway.Gateway.E2E` uses a real account and really sends messages in Teams: ask before running it.
- Ask before deleting or rebuilding `.data/` (login cookies, API keys, and the keys that decrypt them). Open the DB read-only: `sqlite3 'file:.data/gateway.db?mode=ro'`.
- Never print the contents of local secrets (`tools/TeamsGateway.AppHost/appsettings.Local.json`, `.data/keys/`, `spike/.local/`, `.env`). To check whether something is set, look at key names only (`jq keys`).
