# ADR 0014: Rules for agents are written as checks, AGENTS.md only keeps what no check can catch

## Decision

- Every convention a machine can judge becomes a check that fails by itself, with a failure message that says why and what to do. Once it is a check, it is removed from `AGENTS.md`.
  - build: the analyzers in `.editorconfig` (`EnforceCodeStyleInBuild`), the xunit analyzers, `TreatWarningsAsErrors`.
  - [`tests/TeamsGateway.RepoTests`](../../tests/TeamsGateway.RepoTests/README.md): scans the source with Roslyn, and checks the layers of the folders inside a service and the rules for documents (listed in its README).
  - Formatting: C# with `dotnet format whitespace` (by `.editorconfig`), Markdown / JSON / YAML / TOML with dprint (`.config/dprint.jsonc`). (Later changed to `lint-repo` of `hsin19/actions`, the same as in the other repositories, with shellcheck merged in as well; it formats with oxfmt.) (`lint-repo` later moved to [`hsin19/repolint`](https://github.com/hsin19/repolint) and was renamed repolint, which checks the rules for documents too.)
  - Pull requests: `tools/check-commit-msg.sh`, `tools/check-adr-append-only.sh`.
- All of the above goes into `task check` (`Taskfile.yml`), and each CI step calls the same tasks, so all that is left of the commands in `AGENTS.md` is "run `task check` after a change". Task and not pnpm: there is no JS in the repository, and a whole Node toolchain just to run scripts is not worth it. (Later `lint-repo` runs oxfmt with `npx`, so Node.js is needed, but there is still no `package.json` in the repository.)
- `AGENTS.md` only keeps the commands, the safety rules, and the reminder to keep the READMEs in sync (that reminder later moved to the global rules in [`hsin19/dotfiles`](https://github.com/hsin19/dotfiles/blob/main/.agents/AGENTS.md), which apply to every repository). To keep any other guiding principle, it first has to pass the ablation eval below.

## Background

The original `AGENTS.md` (8.7 KB) went into the context of every session in full, and most of it repeated the code or was a rule a machine could check. Some rules were not kept even though they were written down: for example, after "the body of an old ADR is not rewritten" was added, ADR 0012 went into main, and then 5 commits rewrote its body (`tools/check-adr-append-only.sh` catches it when run on the history).

After what can be checked was moved out, a blind ablation decided whether the remaining text stays (2026-12):

- Two real tasks (the delivery state of webhooks in the gateway: EF model, both sets of migrations, DTO, API; a note on late messages in the relay: fixed wording in Slack, singular and plural), each condition run 3 times, each time in a clean clone that differs only in its Markdown, with headless Opus, and without loading user-level settings and memory.
- Conditions: A the complete `AGENTS.md` and all documents; B without the "Judgement" section; C only the commands and safety, with every other `.md` deleted.
- Scored out of 20: 16 automatic (build, each group of tests, Postgres, hidden probe tests, whether tests were added, commit format), and another model (Sonnet) looked at the anonymized diff and gave 2 each for documents and quality. The rule was set in advance: an extra section only stays if its median beats the condition with one section less by 2 points or more.
- Result: every condition passed all probes, added tests, and wrote its comments in Traditional Chinese, and every run that finished normally also committed with a valid message, even C with no documents at all. The medians were A 19 / 19, B 19 / 18, C 20 / 20 (the two tasks). Neither section reached the threshold, so both were deleted.
- The only behavior the text bought was that the README is changed along: all 6 runs of A updated the matching README, and of the 6 runs of B that finished normally only 1 did (with all documents there). But A also scored lower on quality (it changed an ADR and wrote comments beyond what was needed). So `AGENTS.md` only keeps this one line as a reminder, and no hook for a single agent is maintained.

## Costs and caveats

- The specifications of both tasks were very clear and the automatic score was almost always full, so what the eval can tell apart lies mostly in the judge's 4 points. With few tasks and few samples, the conclusion only holds for work "with a clear specification and checks to fall back on". C had no documents to change, so that item was not scored and the rest was scaled back to 20, which favors C.
- For the principles in the "Judgement" section that no task touched (how to write ADRs, how to write comments), there is only no evidence that they help, not proof that they do not. What can be checked is a check already; for the rest, follow how the repository does it.
- Rules do not go into hooks that only one agent has (such as Claude Code's `.claude/hooks/`): they would not run with another agent, and a set would have to be maintained for each vendor's tool. All checks go through `task check` and CI, and what they cannot catch is handled by `AGENTS.md` across agents.
- Before adding another rule to `AGENTS.md`, try to make it a check first. If that cannot be done, keep it only after an eval done the same way.
