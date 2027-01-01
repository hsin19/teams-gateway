# teams-gateway

Wraps personal Microsoft Teams (teams.live.com) into an interface for CLIs, apps, and other services. Personal Teams has no bot API, no webhooks, and no official API.
This monorepo signs in with a dedicated account, offers REST plus a real-time event stream, and builds components such as the Slack relay on top.
The goal is to run it on one machine (or in the cloud), so that anyone who wants to build a Teams bot only has to speak HTTP.

## Components

**Services** (deployed, and offer something to the outside)

| Path                               | What it is                                                                                                                                      |
| ---------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------- |
| `services/TeamsGateway.Gateway`    | Teams → HTTP/SSE gateway (list chats, read, send, event stream)                                                                                 |
| `services/TeamsGateway.SlackRelay` | Subscribes to the gateway and relays messages into Slack, and can also go from Slack back to Teams (Slack alone is enough to receive and reply) |

**How to connect** (there is no packaged client)

- Agents: the gateway's own MCP server (`/mcp`). How to connect and its tools are in [`docs/mcp.md`](docs/mcp.md).
- Programs and long-running subscribers: call `/v1` (REST) and `/v1/events` (SSE) directly. Reconnecting, heartbeats, and deduplication are in the [gateway README](services/TeamsGateway.Gateway/README.md), "Public API".

**Shared code and orchestration** (not services, not deployed on their own)

| Path                                    | What it is                                                                                                                  |
| --------------------------------------- | --------------------------------------------------------------------------------------------------------------------------- |
| `packages/TeamsGateway.Contracts`       | Public wire DTOs, shared by the services and .NET clients                                                                   |
| `packages/TeamsGateway.ServiceDefaults` | Shared Aspire defaults (OTel / health / resilience)                                                                         |
| `tools/TeamsGateway.AppHost`            | Aspire orchestration: starts gateway + relay together for local development (not deployed)                                  |
| `spike/`                                | Throwaway Python scripts that reverse-engineer the unofficial API; findings are in [`spike/FINDINGS.md`](spike/FINDINGS.md) |

How a service is layered inside is in [`docs/layers.md`](docs/layers.md). The reasons for the tech stack, the structure, and other decisions are in [`docs/adr/`](docs/adr/) (0001 tech stack, 0002 structure inside a service, 0003 monorepo, 0004 run locally first, 0005 MCP as the agent interface, 0006 pluggable event pipeline, 0007 the local machine is for development only, 0008 database switchable between SQLite / Postgres, 0009 EF migrations, 0010 images built by the SDK, 0011 authentication apart from authorization, with Cloudflare Access, 0012 sending from Slack to Teams, 0013 syncing later edits / deletions in Slack to Teams, 0014 rules for agents written as checks, 0015 read-only API keys and keys limited to chats, 0016 message search).

## Getting started

The local machine is for development only (ADR 0007); for production see "Deployment" below. The global `aspire` CLI must be the same version as `Aspire.Hosting.AppHost` in `Directory.Packages.props` (`dotnet tool update -g Aspire.Cli --version <same version>`; without a version it jumps to the newest major). An older CLI hands over to the newer one through `dnx`, the outer one cannot connect, and `aspire start` has everything killed after exactly 120 seconds (the log says `Timed out waiting 120s for AppHost to start`).

```
dotnet build        # build the whole solution
aspire run          # start dashboard + gateway (localhost:5199) + slack-relay; aspire start runs them in the background
task check:slim     # after every change: checks and tests at the same time; task fix repairs what it can, task --list shows the rest
task check          # before a pull request: everything CI runs. E2E sends real messages and is left out, so it is the same as check:slim
```

`task check` needs [Task](https://taskfile.dev), uv, and Node.js (`brew install go-task uv node`), and the Postgres tests need Docker.

Local secrets and settings go in `tools/TeamsGateway.AppHost/appsettings.Local.json` (gitignored). The keys are the environment variable names the services read, and the AppHost passes them on unchanged to the service they belong to (`AppHost.cs` shows which goes where):

```jsonc
{
  "Gateway__AdminToken": "…", // make your own, for example openssl rand -hex 24
  "Relay__Gateway__ApiKey": "tgw_…", // create it with POST /admin/api-keys after the gateway bootstrap
  "Relay__Slack__BotToken": "xoxb-…",
  "Relay__Slack__Routes__0__Chat": "19:…@thread.v2", // Teams chat → Slack channel; lists are flattened to __<i>__
  "Relay__Slack__Routes__0__Channel": "C…", // locally, only point at the Slack test channel (ADR 0007)
  "Gateway__Database__Provider": "Postgres", // optional: use a Postgres container (needs Docker); not set = SQLite (ADR 0008)
}
```

The gateway's bootstrap (linking a Teams account) and its API are in [`services/TeamsGateway.Gateway/README.md`](services/TeamsGateway.Gateway/README.md).

## Deployment

Each of the two services has one image. CI releases them daily, and you can also push a `v*` tag yourself ([`.github/workflows/`](.github/workflows/README.md)): `ghcr.io/hsin19/teams-gateway` and `ghcr.io/hsin19/teams-slack-relay`, tagged with the version (`1.0.0`, `1.0`) and `sha-<short sha>`. One tag holds both `linux/amd64` and `linux/arm64`. The .NET SDK builds the images directly, without a Dockerfile (ADR 0010). Deployment settings such as the compose file live where it is deployed, not in this repository.

|                   | gateway                                                                                                                                                                                                                | relay                                                                                                                                                             |
| ----------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Replicas          | 1: one Trouter connection, a single writer                                                                                                                                                                             | 1: more replicas would post to Slack twice                                                                                                                        |
| Runs as           | JIT (base image `aspnet` chiseled)                                                                                                                                                                                     | Native AOT (base image `runtime-deps` chiseled; small image, little memory)                                                                                       |
| Port              | 8080 (HTTP)                                                                                                                                                                                                            | 8080 (HTTP, only `/health`, `/alive`, `/version`)                                                                                                                 |
| Persistence       | `/data` volume: DataProtection keys, and `gateway.db` with SQLite. uid 1654 must be able to write to it (for a bind mount, `chown 1654:1654` first)                                                                    | None: its state is in the metadata of Slack messages                                                                                                              |
| Health check      | `/health`: includes the DB                                                                                                                                                                                             | `/health`: Healthy only when the settings are complete and it is connected to the gateway's event stream; `/alive`: the process responds                          |
| Version           | `/version` (plain text, such as `1.2.3+33be044`); OpenAPI's `info.version` is the same                                                                                                                                 | `/version`                                                                                                                                                        |
| Required settings | `Gateway__AdminToken` (or a Cloudflare Access identity instead, see the gateway README); with Postgres also `Gateway__Database__Provider=Postgres` and `ConnectionStrings__gateway` (a database only the gateway uses) | `Relay__Gateway__BaseUrl`, `Relay__Gateway__ApiKey`, `Relay__Slack__BotToken`; mount the Routes as a file at `/app/appsettings.Local.json` (readable by uid 1654) |

- The version is baked in at build time: a release carries the tag's version followed by the 7-character commit (Source Link reads it from git); a local build is `0.0.0-dev+<commit>` (`Directory.Build.props` at the root). OTel's `service.version` carries it too, so logs / traces tell which version they came from.
- The images run as non-root (uid 1654) and have no shell, so `docker exec` cannot get in. To investigate, look at the logs, OTel, and the mounted `/data`.
- Turn on init (`init: true` in compose). Without it `dotnet` is the container's PID 1, and an unhandled exception on a background thread leaves the process stuck at 100% CPU instead of ending it, so the restart policy does nothing either. Failures at startup (`/data` not writable, no DB connection) are caught in `Program.cs` and end with exit code 1 with or without init (ADR 0010).
- Schema migrations are applied at startup (ADR 0009). Back up `/data` before an upgrade, plus a `pg_dump` with Postgres. Use version tags, not `latest`, so that upgrading and rolling back have something to go by.
- The bootstrap of a first deployment (importing cookies, subscribing to chats, creating an API key for the relay) and security notes, such as which paths to expose, are in the gateway README.
- With `OTEL_EXPORTER_OTLP_ENDPOINT` set, it sends OpenTelemetry (logs / traces / metrics).
