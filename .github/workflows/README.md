# CI/CD Workflows

## 架構

```
check.yml    push 到 main · workflow_call · workflow_dispatch
             → build · unit test · repo 規則（RepoTests）· functional test（SQLite、Postgres）· C# 排版 · 每個 repo 都一樣的檢查
pr.yml       pull_request → check.yml · commit 訊息、ADR 只加不改 · dependency review → auto-merge（Dependabot）
release.yml  v* tag       → check.yml → 每個 image 在 x64 + arm64 runner 上 build、smoke check → 推 amd64 + arm64 到 GHCR
auto-release.yml  每天 → 有該發的就呼叫 release.yml，由它打 v* tag
canary.yml   每天 · workflow_dispatch → 對部署端跑 E2E（真的發訊息）
```

`check.yml` 是「這棵樹過了沒」的唯一定義。`pr.yml` 和 `release.yml` 都呼叫它，PR 和 release 用同一套標準，清單不會兩邊各長各的。
每個 step 呼叫 `Taskfile.yml` 的一個 task，本機的 `task check` 跑的就是同一組（再加上下面 `pr.yml` 的 `task history`）：
要加檢查就加成 task，在 `check:slim` 和這裡各呼叫一次，不加在別處。`main` 沒有自己的部署 workflow，所以 `check.yml` 也在 push 到 `main` 時跑：
直接 push 或 Dependabot merge 進來的，靠這次跑來守住跟 PR 一樣的標準。

每組測試各自一個 step，條件是 `!cancelled()` 而且 build 成功：一次跑完就看得到所有失敗，不會停在第一個；
編譯錯誤也不會讓後面整排 step 一起紅、把真正的原因埋掉。測試 step 帶 `NO_BUILD=1`：Build step 已經 build 過，task 的 `run: once`
不跨 step，不帶的話每個 step 都會再 build 一次。

Postgres 版的 functional test 經 Aspire 起 container（`GATEWAY_TEST_DB=postgres`）。runner 有 Docker；
DCP 來自 Aspire CLI bundle，PATH 上沒有 `aspire` 時 build 會經 `dnx` 拉跟 `Aspire.Hosting.AppHost` 同版的
`Aspire.Cli` 套件、跑 `aspire setup` 解出 bundle，所以不用另外裝 Aspire CLI。

[`tests/TeamsGateway.RepoTests`](../../tests/TeamsGateway.RepoTests/README.md) 跑 repo 的寫法、分層與文件規則；C# 的排版由 `task format:check` 擋，shell script、workflow、文件、設定檔與 Python 腳本由 `task repo` 擋。這兩個 step 排在最後、不等 build 成功，build 壞了也看得到排版問題。
`task repo` 跑的是 [`hsin19/actions`](https://github.com/hsin19/actions) 的 `lint-repo`：規則與工具版本每個 repo 都一樣，要改去那裡改。
只看 PR 帶進來的變更的放在 `pr.yml` 的 `task history`（commit 訊息格式與既有 ADR 只加不改，細則見 `tools/check-commit-msg.sh`、`tools/check-adr-append-only.sh`）。

E2E 測試（`tests/TeamsGateway.Gateway.E2E`）不在這裡跑：它會真的在 Teams 發訊息，改由 `canary.yml` 每天打部署端。

workflow 用觸發它的事件命名，不叫 `ci.yml`：它們跑的是同一套檢查，CI 不是分辨它們的地方。

## Release

平常不用自己發。`auto-release.yml` 每天 14:17（台北）看 `main` 上一版之後的 commit，由 `tools/next-version.sh` 決定：

| 上一版之後有                                              | 什麼時候發                      |
| --------------------------------------------------------- | ------------------------------- |
| `fix`（含 Dependabot 的安全性更新）                       | 當天，連同其他還沒發的          |
| 其他會進 image 的（`feat`、`perf`、`refactor`、`chore`…） | 離上次發版滿 7 天               |
| 只有 `docs`、`test`、`ci`、`style`                        | 不發                            |
| breaking change（`!` 或 `BREAKING CHANGE:`）              | 不發，workflow 失敗：自己打 tag |

squash 合併的 PR 除了標題，也看內文列出的每個 commit（`* fix: …`）。
自己打 tag 也算一次發版，7 天重新起算。有 `feat` 升 minor，否則升 patch。檢查、build 都過了才打 tag，打完 tag 才推正式版本號，
所以一個版本號只會對到一個 commit。打 tag 前失敗，隔天會自己再試；打 tag 後失敗，隔天不會再試，到那次 run 按 Re-run failed jobs。
不想等就手動觸發 `auto-release.yml`，還沒發的會全部發出去。

要自己決定版本就推一個 tag：`git tag -a v1.2.3 -m v1.2.3 && git push origin v1.2.3`。要帶 `-a`：
沒帶的 tag 沒有自己的時間，7 天會從那個 commit 的時間起算。image 是 `ghcr.io/<owner>/teams-gateway` 與
`ghcr.io/<owner>/teams-slack-relay`，tag 是 `1.2.3`、`1.2` 與 `sha-<短 sha>`。

- 沒有 Dockerfile：`dotnet publish -t:PublishContainer` 照專案設定（`services/Directory.Build.props` 與各自的 csproj，
  見 ADR 0010）出 image 進本機 Docker，再用 `docker` 指令推；workflow 裡沒有 Docker 的 action。
- 每個 image、每個架構各一個 build job，跑在該架構的原生 runner 上（`ubuntu-24.04`、`ubuntu-24.04-arm`）：
  1. build 進本機 Docker。gateway（JIT）直接用 SDK；relay（Native AOT）在 AOT 版的 SDK image（`sdk:11.0-resolute-aot`）裡編，
     跟本機出 image 的做法一樣。
  2. smoke check：gateway 在沒有任何 secret 的情況下要回 `/health` Healthy，relay 要回 `/alive` Healthy
     （它的 `/health` 要有 Slack 頻道、連著 gateway，在這裡一定是 Unhealthy）。gateway 拿到一個屬於 uid 1654
     的 `/data`，跟部署端要準備的一樣。
  3. 過了就把**同一份** image 推成 `<版本>-<rid>`（例如 `1.2.3-linux-arm64`）。推出去的就是跑過的。
- 推到 GHCR 偶爾會回 `unknown blob`，重推就過，所以推 image 和合併 tag 的步驟失敗會自動重試，最多 3 次。
- 四個 build job 都過了，`publish` 才用 `docker buildx imagetools create` 把兩個架構合成一個 image index，
  每個正式 tag 都指向它。中途失敗的話，GHCR 上會留下幾個 `<版本>-<rid>`，但正式 tag 不會出現；部署用的是沒有後綴的正式 tag。
- GHCR 新推的 package 預設是 private。到 package 設定改成 public 一次，或改成授權給部署端的 repo 讀取。
  `org.opencontainers.image.source` label 會把 package 連到這個 repo。

## Canary

`canary.yml` 每天對部署端跑一次 E2E，驗 Teams 的非官方 API 沒有改到讓我們壞掉；失敗時 GitHub 會寄信。
它真的會發訊息，所以只有排程和手動觸發，不掛在 PR 或 push 上（fork 的 PR 本來也拿不到 secret）。

設定放在 **canary** environment 的 secret（Settings → Environments → canary）：

| secret             | 內容                                                                                                      |
| ------------------ | --------------------------------------------------------------------------------------------------------- |
| `GATEWAY_BASE_URL` | 部署端 gateway 的公開網址                                                                                 |
| `GATEWAY_API_KEY`  | canary 專用的 API key（`POST /admin/api-keys`，name 用 `e2e-canary`），不跟其他訂閱者共用，外洩時單獨撤掉 |
| `TEAMS_E2E_CHAT`   | 發話 round-trip 用的自測群，要在部署端的 gateway 上訂閱（推播測試靠它）                                   |

開始前先打 `/version`，把目標的版本記在 log 與 run summary，失敗時對得上是哪一版。
runner 上只有 API key，Teams cookie 一直待在部署端。少了任一個 secret，第一個 step 就會失敗：
不然打 gateway 的測試會因為沒有 key 全部 skip，變成假綠燈。

## Dependency review

**Dependency graph** 打開之前，`pr.yml` 的 `dependency-review` job 會讓每個 PR 都失敗，訊息是
"Dependency review is not supported on this repository"。打開 Dependabot alerts（Settings → Advanced Security）
會一併打開它。這個 job 也是 `auto-merge` 的前提，graph 沒開的話 Dependabot 的 PR 都不會 merge。

## Dependabot auto-merge

`pr.yml` 的 `auto-merge` job 在 `check` 與 `dependency-review` 都綠燈後，把 Dependabot 的 PR 交給共用的
[`dependabot-automerge.yml`](https://github.com/hsin19/actions)，用 `secrets.AUTOMERGE_TOKEN` squash-merge。check 跑完之後
`main` 若動過就不 merge，改讓 PR rebase 到新的 `main` 上、再過一次檢查；理由寫在那個 repo 的 README。

用專用的 token 而不是預設的 `GITHUB_TOKEN`：`GITHUB_TOKEN` 做的 push 不會觸發別的 workflow，merge 之後的 `main` 就不會跑
`check.yml`。設定方式：

1. 建一把只給這個 repo 的 fine-grained personal access token，**Contents** 與 **Pull requests** 設成 read and write，
   **不設到期日**：token 過期的話，CI 照樣綠燈，auto-merge 卻會默默停擺。
2. 加成 **Dependabot** secret，名稱 `AUTOMERGE_TOKEN`（Settings → Secrets and variables → Dependabot）。
   Dependabot 的 PR 讀的是 Dependabot 的 secret，不是 Actions 的。

`release.yml` 用到的 action 在 `check.yml` 也都有用到，所以 PR 綠燈就涵蓋了它們的升級。要維持這樣：
只在打 tag 時才用到的 action，第一次跑就是真的 release，那它就要放進名稱以 `-manual` 結尾的 Dependabot group，
共用 workflow 會跳過這種 group、留給人看。

NuGet 的安全性更新在 `dependabot.yml` 有自己的一段：它照告警所在的專案目錄跑，不吃 `/` 那段的設定。
標題用 `fix:`，跟一般升級的 `chore:` 分開。新增放專案的上層目錄時，那段的 `directories` 要一起加。

base image 沒有固定版本，也不需要 Dependabot：`resolute-chiseled` 是浮動 tag，每次 release 都會拿到最新修補過的 runtime。
