# ADR 0004: Run locally first (no container, not exposed)

> Superseded by ADR 0007: the local machine is for development only and runs with Aspire, no longer kept running by launchd (`ops/` has been removed).

## Decision

The gateway first runs on the local `localhost` as a macOS LaunchAgent, **without** installing Docker and **without** opening a public domain / tunnel. Clients and skills are on the same machine and connect through `127.0.0.1`.

## Background

The original idea was a container + Cloudflare Tunnel. But after taking stock:

- Everything that connects to the gateway for now (clients, skills) is on the same Mac, and nothing needs to connect from outside.
- Running Docker locally just to keep it up would use more resources, not fewer (the opposite of the original wish not to "take hundreds of MB").

So it starts with the lightest way: publish, and have launchd run the DLL (about 150–170MB RSS).

## When it has to be exposed later

Do Docker + Cloudflare Tunnel (or move to the cloud) then. By that time the gateway is already a pure HTTP service, all its data is in `.data/` (mounting a volume is enough), and authentication has API keys / the admin token, so containerizing needs no code change. That road stays open; there is no hurry.

## Operation

`ops/service.sh install | bootstrap <cookies.json> | key <name> | restart | status | logs | uninstall`.
The data (cookies / tokens / SQLite) is in `.data/` in the repository; the admin token is in `.env` (both gitignored).
