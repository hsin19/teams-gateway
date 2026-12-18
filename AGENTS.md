# AGENTS.md

個人版 Teams（teams.live.com）→ HTTP / SSE gateway，加上把訊息轉進 Slack 的 relay；.NET 11 + Aspire。元件見 [`README.md`](README.md)，設計決策見 [`docs/adr/`](docs/adr/)。

寫法規則大多已經是檢查：`task check` 跑 CI 的全部（`.editorconfig` 的 analyzer、排版、`tests/TeamsGateway.RepoTests`、`MigrationTests`、commit 訊息與 ADR）。照失敗訊息改；這份只寫檢查抓不到的事。

## 指令

```
task check                                          # 改完跑這個：CI 跑的全部，E2E 除外（Postgres 那組要 Docker）
task format                                         # 排版不用手調：C# 照 .editorconfig，其他照 .dprint.jsonc
task test:gateway -- --filter-method '*Reaction*'   # 只跑一組裡的幾個；task --list 看全部
```

## 文件

- 改了元件的對外行為（API 欄位、Slack 固定字、設定與預設值、啟動方式）時，順手檢查並更新它上層最近的 `README.md`。

## 安全

- `tests/TeamsGateway.Gateway.E2E` 用真帳號、會真的在 Teams 發訊息：要跑先問。
- `.data/`（登入 cookie、API key 與解密用的 key）刪除或重建前先問；DB 用唯讀開：`sqlite3 'file:.data/gateway.db?mode=ro'`。
- 本機 secret（`tools/TeamsGateway.AppHost/appsettings.Local.json`、`.data/keys/`、`spike/.local/`、`.env`）不印內容，要確認有沒有設只看鍵名（`jq keys`）。
