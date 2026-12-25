# AGENTS.md

個人版 Teams（teams.live.com）→ HTTP / SSE gateway，加上把訊息轉進 Slack 的 relay；.NET 11 + Aspire。元件見 [`README.md`](README.md)，設計決策見 [`docs/adr/`](docs/adr/)。

寫法規則大多已經是檢查：`task check` 跑 CI 的全部（見 `Taskfile.yml`）。照失敗訊息改；這份只寫檢查抓不到的事。

## 指令

```
task check:slim                                     # 每次改完跑：檢查和測試同時跑（Postgres 那組要 Docker）
task check                                          # 開 PR 前跑：CI 跑的全部。E2E 會真的發訊息，不在裡面，所以跟 check:slim 一樣
task fix                                            # 排版不用手調：C# 照 .editorconfig，其他跟每個 repo 一樣（hsin19/actions 的 lint-repo）
task test:gateway -- --filter-method '*Reaction*'   # 只跑一組裡的幾個；task --list 看全部
```

## 文件

- 改了元件的對外行為（API 欄位、Slack 固定字、設定與預設值、啟動方式）時，順手檢查並更新它上層最近的 `README.md`。

## 安全

- `tests/TeamsGateway.Gateway.E2E` 用真帳號、會真的在 Teams 發訊息：要跑先問。
- `.data/`（登入 cookie、API key 與解密用的 key）刪除或重建前先問；DB 用唯讀開：`sqlite3 'file:.data/gateway.db?mode=ro'`。
- 本機 secret（`tools/TeamsGateway.AppHost/appsettings.Local.json`、`.data/keys/`、`spike/.local/`、`.env`）不印內容，要確認有沒有設只看鍵名（`jq keys`）。
