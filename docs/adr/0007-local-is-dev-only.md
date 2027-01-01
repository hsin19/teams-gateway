# ADR 0007: The local machine is for development only, run with Aspire

## Decision

- There is no "production" on the local machine, only development: `aspire run` starts gateway + slack-relay + dashboard together, started only when needed and restarted after a change. No more keeping it running with launchd.
- Production will run containers on another machine later (`docker-compose.yml`, `DEPLOY.md`). When it goes live, bootstrap again there and set up the Slack channels anew, without carrying over the local data. (Later the compose file and the deployment guide moved to where it is deployed, and the repository only builds the images in CI, see the root README, "Deployment".)
- Separate Slack channels: locally, only relay into the Slack test channel, and do not tie production to the test channel. (After ADR 0012: when the relay reads metadata in a channel it only accepts what its own bot posted, so if the local machine uses another Slack app, production can also relay the Teams chat used for testing into the same test channel, and the two do not disturb each other. To develop sending locally, another app is a must: Socket Mode connections of the same app take events from each other.) Until production is live, the local machine keeps using the existing 4 Routes for now (including the Teams chat used for testing → the Slack test channel). Once it is live, all local Routes point at the test channel, and only production posts to the other real channels.
- Supersedes ADR 0004.

## Background

0004 used launchd to keep the gateway running locally and used that as "production", and development ended up with a parallel way of running:

- The gateway ran a published version, so a code change needed `ops/service.sh restart` to publish again, while the relay was run separately with `dotnet run`.
- Two sets of settings that did not match: the admin token in `.env`, and the relay's secrets in another `.env`; launchd listened on 5199, and `dotnet run` / Aspire on 5243; one `DataDir` pointed at the repository root, and the other fell back to the project directory. `aspire run` would connect to an empty DB.
- The log was a text file without timestamps, so looking into something meant going back to the time columns in the DB.

In the end it will be deployed to another machine, and keeping it running locally is only a transition. Improving that further (automatic restarts, log rotation) is work on something that will be thrown away. What matters at this stage is development that is stable and easy to reproduce, not that no message is lost: what was not received while stopped or asleep is filled in by backfill / polling the next time the gateway starts, and that is enough.

## How to run it in development

- The AppHost (`tools/TeamsGateway.AppHost`) connects the settings:
  - The gateway is fixed at `localhost:5199` (`launchSettings.json`), and the relay, clients, MCP, and E2E all point there by default.
  - `Gateway__DataDir` points at `.data/` in the repository root, so it does not split up because of different content roots.
  - The relay gets the gateway's address from the gateway's endpoint, and only starts once the gateway's `/health` passes.
- Local secrets and settings go in `tools/TeamsGateway.AppHost/appsettings.Local.json` (gitignored). The keys are directly the flat environment variable names the services read (`Gateway__AdminToken`, `Relay__Slack__BotToken`…), and the AppHost turns them into env unchanged for the service they belong to. `AppHost.cs` shows which environment variables production needs and who uses each, without another layer of parameter names to match up. What is not set is not passed, and the service deals with the missing value itself, so it also starts before the first bootstrap, when there is no API key yet.
- Logs / traces / metrics are in the dashboard (the structured log has times). The dashboard keeps no history, so for anything older still look at the time columns in the DB.
