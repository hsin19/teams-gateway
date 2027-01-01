# CI/CD Workflows

## Architecture

```
check.yml    push to main · workflow_call · workflow_dispatch
             → build · unit tests · repository rules (RepoTests) · functional tests (SQLite, Postgres) · C# formatting · the checks every repository shares
pr.yml       pull_request → check.yml · commit messages, ADRs only added to · dependency review → auto-merge (Dependabot)
release.yml  v* tag       → check.yml → build and smoke check each image on x64 + arm64 runners → push amd64 + arm64 to GHCR
auto-release.yml  daily → calls release.yml when there is something to release, which then creates the v* tag
canary.yml   daily · workflow_dispatch → run E2E against the deployment (really sends messages)
```

`check.yml` is the only definition of "does this tree pass". Both `pr.yml` and `release.yml` call it, so pull requests and releases meet the same standard and no two lists drift apart.
Each step calls one task in `Taskfile.yml`, and `task check` on your machine runs the same set (plus `task history` from `pr.yml`, below):
to add a check, add a task, and call it once in `check:slim` and once here, nowhere else. `main` has no deploy workflow of its own, so `check.yml` also runs on pushes to `main`:
what is pushed directly or merged by Dependabot is held to the same standard as a pull request by this run.

Each group of tests is a step of its own, on the condition `!cancelled()` and a successful build: one run shows every failure instead of stopping at the first,
and a compile error does not turn a whole row of later steps red and bury the real cause. The test steps carry `NO_BUILD=1`: the Build step has built already, and a task's `run: once`
does not reach across steps, so without it every step would build again.

The Postgres version of the functional tests starts a container through Aspire (`GATEWAY_TEST_DB=postgres`). The runner has Docker;
DCP comes from the Aspire CLI bundle. When there is no `aspire` on the PATH, the build uses `dnx` to fetch the `Aspire.Cli` package
in the same version as `Aspire.Hosting.AppHost` and runs `aspire setup` to unpack the bundle, so the Aspire CLI does not have to be installed.

[`tests/TeamsGateway.RepoTests`](../../tests/TeamsGateway.RepoTests/README.md) runs the repository's conventions and layer rules. C# formatting is held by `task format:check`; shell scripts, workflows, documents, config files, and Python scripts by `task repo`. These two steps come last and do not wait for the build to succeed, so formatting problems show even when the build is broken.
`task repo` runs [`hsin19/repolint`](https://github.com/hsin19/repolint): its rules and tool versions are the same in every repository, so change them there.
What only looks at the changes a pull request brings in is `task history` in `pr.yml` (the format of commit messages, and existing ADRs only added to; details in `tools/check-commit-msg.sh` and `tools/check-adr-append-only.sh`).

The E2E tests (`tests/TeamsGateway.Gateway.E2E`) do not run here: they really send messages in Teams, so `canary.yml` runs them against the deployment once a day instead.

Workflows are named after the event that triggers them, not `ci.yml`: they all run the same checks, so CI is not what tells them apart.

## Release

Normally you do not release by hand. Every day at 14:17 (Taipei) `auto-release.yml` looks at the commits on `main` since the last version, and `tools/next-version.sh` decides:

| Since the last version there are                                       | When it releases                                             |
| ---------------------------------------------------------------------- | ------------------------------------------------------------ |
| `fix` (including Dependabot's security updates)                        | The same day, together with everything else not yet released |
| Others that end up in the image (`feat`, `perf`, `refactor`, `chore`…) | 7 full days after the last release                           |
| Only `docs`, `test`, `ci`, `style`                                     | No release                                                   |
| A breaking change (`!` or `BREAKING CHANGE:`)                          | No release, and the workflow fails: push a tag yourself      |

For a squash-merged pull request it looks at every commit listed in the body (`* fix: …`) as well as the title.
A tag you push yourself counts as a release too, and the 7 days start again. With a `feat` the minor version goes up, otherwise the patch version. It only creates the tag after the checks and builds pass, and only pushes the real version tags after that,
so a version only ever belongs to one commit. If it fails before the tag, it tries again by itself the next day. If it fails after the tag, it does not try again the next day: go to that run and press Re-run failed jobs.
If you do not want to wait, trigger `auto-release.yml` by hand, and everything not yet released goes out.

To pick the version yourself, push a tag: `git tag -a v1.2.3 -m v1.2.3 && git push origin v1.2.3`. The `-a` is needed:
a tag without it has no time of its own, and the 7 days would count from that commit's time. The images are `ghcr.io/<owner>/teams-gateway` and
`ghcr.io/<owner>/teams-slack-relay`, tagged `1.2.3`, `1.2`, and `sha-<short sha>`.

- There is no Dockerfile: `dotnet publish -t:PublishContainer` builds the image into the local Docker from the project settings (`services/Directory.Build.props` and each csproj,
  see ADR 0010), and the `docker` command pushes it. The workflow uses no Docker actions.
- Each image has one build job per architecture, on a native runner of that architecture (`ubuntu-24.04`, `ubuntu-24.04-arm`):
  1. Build into the local Docker. The gateway (JIT) uses the SDK directly; the relay (Native AOT) is compiled in the AOT version of the SDK image (`sdk:11.0-resolute-aot`),
     the same way as building the image locally.
  2. Smoke check: without any secret, the gateway has to answer `/health` with Healthy, and the relay `/alive` with Healthy
     (its `/health` needs a Slack channel and a connection to the gateway, so here it is always Unhealthy). The gateway gets a `/data` that belongs to uid 1654,
     just as a deployment has to prepare it.
  3. When that passes, **the same** image is pushed as `<version>-<rid>` (for example `1.2.3-linux-arm64`). What is pushed is what has run.
- Pushing to GHCR sometimes answers `unknown blob`, and pushing again works, so the steps that push images and merge tags retry by themselves on failure, at most 3 times.
- Only when all four build jobs pass does `publish` use `docker buildx imagetools create` to join the two architectures into one image index
  that every real tag points to. If it fails halfway, a few `<version>-<rid>` are left on GHCR but the real tags do not appear; deployments use the real tags, which have no suffix.
- A package newly pushed to GHCR is private by default. Go to its package settings once and make it public, or give the deployment's repository read access.
  The `org.opencontainers.image.source` label links the package to this repository.

## Canary

`canary.yml` runs E2E against the deployment once a day, to check that Teams' unofficial API has not changed in a way that breaks us. When it fails, GitHub sends an e-mail.
It really sends messages, so it only runs on a schedule or by hand, not on pull requests or pushes (a pull request from a fork would not get the secrets anyway).

Its settings are secrets of the **canary** environment (Settings → Environments → canary):

| Secret             | Contents                                                                                                                                                                  |
| ------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GATEWAY_BASE_URL` | The public URL of the deployed gateway                                                                                                                                    |
| `GATEWAY_API_KEY`  | An API key only the canary uses (`POST /admin/api-keys`, with `e2e-canary` as its name), not shared with other subscribers, so that it can be revoked alone when it leaks |
| `TEAMS_E2E_CHAT`   | The test chat for the send round trip. Subscribe to it on the deployed gateway (the push test relies on it)                                                               |

It first calls `/version` and records the target's version in the log and the run summary, so a failure can be matched to a version.
The runner only has the API key; the Teams cookies stay on the deployment. If any secret is missing, the first step fails:
otherwise every test that calls the gateway would be skipped for lack of a key, and turn into a false green.

## Dependency review

Until the **Dependency graph** is turned on, the `dependency-review` job in `pr.yml` fails every pull request with
"Dependency review is not supported on this repository". Turning on Dependabot alerts (Settings → Advanced Security)
turns it on as well. This job is also a condition for `auto-merge`: without the graph, no Dependabot pull request is merged.

## Dependabot auto-merge

When `check` and `dependency-review` are both green, the `auto-merge` job in `pr.yml` hands Dependabot's pull request to the shared
[`dependabot-automerge.yml`](https://github.com/hsin19/actions#dependabot-auto-merge) to squash-merge. When it rebases and checks again first,
and how to create `AUTOMERGE_TOKEN`, is in that repository's README.

Every action `release.yml` uses is also used in `check.yml`, so a green pull request covers their upgrades. To keep it that way:
an action only used when tagging runs for the first time in a real release, so it has to go into a Dependabot group whose name ends in `-manual`,
which the shared workflow skips and leaves for a person to look at.

NuGet security updates have a section of their own in `dependabot.yml`: they run in the directory of the project the alert is about and do not use the settings of the `/` section.
Their titles use `fix:`, apart from the `chore:` of ordinary upgrades. When you add a new parent directory for projects, add it to that section's `directories` too.

The base images have no pinned version and need no Dependabot: `resolute-chiseled` is a floating tag, and every release gets the runtime with the latest fixes.
