# ADR 0001: Tech stack

## Decision

.NET 10 + Aspire + ASP.NET Core (Minimal API) + EF Core (SQLite), on the ordinary JIT CoreCLR, **without Native AOT**. (Later the relay changed to Native AOT: it has no EF Core, and ServiceDefaults passes the AOT analysis; the gateway stays on JIT.)

## Background and trade-offs

| Need                                                | Choice                                                      | Reason                                                                                                                                                                                                                                                                          |
| --------------------------------------------------- | ----------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| A DB that is easy to move to a production one later | EF Core + SQLite                                            | The provider can be swapped. The DbContext is registered in one place, so changing to Postgres / SQL Server later is one line, plus Aspire's first-party EF integration (later changed to switching between SQLite / Postgres by a setting, see ADR 0008)                       |
| A project framework that goes to the cloud easily   | .NET Aspire                                                 | ServiceDefaults (OTel / health / resilience) + dashboard. The AppHost is only for dev, and production only deploys the gateway container, which makes a containerized deployment easy later (later the relay is deployed as a container too, see the root README, "Deployment") |
| Little memory                                       | Workstation GC (not server, not concurrent), not Native AOT | See below                                                                                                                                                                                                                                                                       |

### Why not Native AOT

Native AOT was meant to save memory at first, and was dropped later:

1. **AOT in EF Core is still experimental as of EF 10, and officially marked as not for production**. Dynamic queries throw `Query wasn't precompiled` right at run time. Aspire itself is not AOT-friendly either. (The AppHost indeed is not, but the ServiceDefaults that services use has no AOT warnings any more in .NET 10, which is what let the relay change to AOT.)
2. **The reason to save memory is gone**: what was feared to take hundreds of MB was the Chromium needed to sign in to Teams. The spike (see `spike/FINDINGS.md`) has confirmed that **no browser is needed at run time**: getting tokens, reading, sending, and receiving pushes are all HTTP / WebSocket, and the browser is used only once, to get the cookies at the first login.

So it uses JIT, with the workstation GC (`ServerGarbageCollection=false`) to keep resident memory in the tens of MB. That is enough for the original wish, without giving up EF Core and Aspire.

## Consequences

- Development: `aspire run` (AppHost) starts dashboard + gateway, or `dotnet run` runs the gateway alone.
- Moving to a production DB later: change the DbContext's `UseSqlite` to the matching provider, add the database resource to the AppHost, and change the client to a first-party integration such as `Aspire.Npgsql.EntityFrameworkCore.PostgreSQL`.
- `MessagePack`, which comes in through the AppHost, has known vulnerabilities (NuGet audit NU1902/NU1903). It is only used in dev and not deployed, so they are lowered to warnings that do not stop the build (`Directory.Build.props`).
