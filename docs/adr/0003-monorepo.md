# ADR 0003: Monorepo structure

## Decision

One repository holds everything of the "personal Teams integration" platform: the gateway service, the future slack-relay service, and the clients (CLI / Python).

```
services/     services that can be deployed
  TeamsGateway.Gateway      Teams → HTTP/SSE gateway (implemented)
  TeamsGateway.SlackRelay/  subscribes to the gateway and relays messages into Slack (Phase 1: Teams→Slack is done)
packages/       shared across projects
  TeamsGateway.Contracts    public wire DTOs (shared by the gateway and the .NET relay)
  TeamsGateway.ServiceDefaults  shared Aspire defaults (OTel / health / resilience)
tools/      Aspire orchestration (only in dev)
  TeamsGateway.AppHost
clients/      clients for others to connect with
  python/                   Python client (planned)
  cli/                      CLI (planned)
spike/        throwaway Python scripts for reverse engineering
docs/
```

(Now: the Python client was built, nobody ever used it, and it fell behind the API, so it was deleted in 2026-12; the CLI was never built. So `clients/` is gone altogether, and how to connect over MCP moved to `docs/mcp.md`. Phase 1 of slack-relay is done, see `services/TeamsGateway.SlackRelay/README.md`.)

## Why

- **One account and one set of unofficial APIs are hard to maintain across several repositories**: the gateway, relay, and clients share the same contract, and together a contract change is made in one go.
- **Shared contract**: `TeamsGateway.Contracts` lets the gateway and the future .NET slack-relay share the same DTOs; the Python client follows the same contract separately.
- **Each can be built / deployed on its own**: each of `services/*` builds its own container, each of `clients/*` is published on its own; `apphost` only orchestrates locally and is not deployed.

## What slack-relay is (planned)

A service of its own that connects to the gateway's `GET /v1/events` (SSE) with an API key, relays Teams messages into the matching Slack channel, and when needed relays replies in Slack back to Teams through the gateway's `POST /v1/chats/{id}/messages`. The goal: in daily use, looking at Slack is enough to deal with Teams.

It is a **subscriber** of the gateway and does not touch Teams' unofficial API, so it is completely decoupled from the gateway: when the gateway changes what is underneath, the relay is not affected.
