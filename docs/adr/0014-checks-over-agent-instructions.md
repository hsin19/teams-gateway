# ADR 0014：給 agent 的規則寫成檢查，AGENTS.md 只留檢查抓不到的事

## 決定

- 能由機器判斷的寫法規則都做成會自己失敗的檢查，失敗訊息寫為什麼、怎麼改；做成檢查之後就從 `AGENTS.md` 刪掉。
  - build：`.editorconfig` 的 analyzer（`EnforceCodeStyleInBuild`）、xunit analyzer、`TreatWarningsAsErrors`。
  - [`tests/TeamsGateway.RepoTests`](../../tests/TeamsGateway.RepoTests/README.md)：用 Roslyn 掃原始碼、服務內資料夾分層與文件規則（清單見它的 README）。
  - 排版：C# 用 `dotnet format whitespace`（照 `.editorconfig`），Markdown / JSON / YAML / TOML 用 dprint（`.config/dprint.jsonc`）。（後來改用 `hsin19/actions` 的 `lint-repo`，跟其他 repo 同一套，shellcheck 也併進去；它的排版用 oxfmt。）（`lint-repo` 後來搬到 [`hsin19/repolint`](https://github.com/hsin19/repolint)，改名 repolint，文件規則也由它檢查。）
  - PR：`tools/check-commit-msg.sh`、`tools/check-adr-append-only.sh`。
- 上面這些都收進 `task check`（`Taskfile.yml`），CI 的每個 step 呼叫同一組 task，`AGENTS.md` 的指令就只剩「改完跑 `task check`」。用 Task 不用 pnpm：repo 裡沒有 JS，只為了跑 script 多一整套 Node 工具鏈不划算。（後來 `lint-repo` 用 `npx` 跑 oxfmt，所以要有 Node.js，但 repo 裡一樣沒有 `package.json`。）
- `AGENTS.md` 只留指令、安全規則與 README 同步提醒（這句提醒後來搬到 [`hsin19/dotfiles`](https://github.com/hsin19/dotfiles/blob/main/.agents/AGENTS.md) 的全域規則，每個 repo 都適用）。其餘的判斷原則要留，得先通過下面的 ablation eval。

## 背景

原本的 `AGENTS.md`（8.7 KB）每個 session 都整份進 context，裡面大多是重述程式碼，或機器就能檢查的規則。有些規則寫著也沒守住：例如「舊 ADR 正文不改寫」寫進去之後，ADR 0012 進了 main，又有 5 個 commit 改寫了它的正文（`tools/check-adr-append-only.sh` 對歷史跑會抓到）。

把能檢查的移走以後，用盲測 ablation 決定剩下的文字留不留（2026-12）：

- 兩個真實的任務（gateway 的 webhook 投遞狀態：EF model、兩套 migration、DTO、API；relay 的晚到訊息註記：Slack 固定字、單複數），每個條件跑 3 次，每次是乾淨的 clone、只差 Markdown，headless Opus，不載入使用者層級的設定與記憶。
- 條件：A 完整的 `AGENTS.md` 與所有文件；B 拿掉「判斷」一節；C 只留指令與安全、刪掉其他所有 `.md`。
- 評分 20 分：自動 16 分（build、各組測試、Postgres、隱藏的 probe 測試、有沒有補測試、commit 格式），另一個模型（Sonnet）看去識別化的 diff 給文件與品質各 2 分。事先定好規則：多出來的那節，中位數要贏過少一節的條件 2 分以上才留。
- 結果：每個條件都通過全部 probe、都補了測試、註解都是繁體中文，正常跑完的也都用合格的訊息 commit，連完全沒有文件的 C 也一樣。中位數 A 19 / 19、B 19 / 18、C 20 / 20（兩個任務），兩節都沒過門檻，所以刪掉。
- 文字唯一買到的行為是 README 跟著改：A 的 6 次全部更新了對應的 README，B 正常跑完的 6 次只有 1 次（文件都在）；但 A 的品質分也比較低（多改了 ADR、多寫註解）。因此 `AGENTS.md` 只保留這一行提醒，不為單一 agent 維護專用 hook。

## 代價與注意

- 兩個任務的規格都寫得很清楚，自動評分幾乎全部滿分，eval 的鑑別力主要在 judge 的 4 分；任務、樣本都少，結論只適用於「規格清楚、有檢查兜底」的工作。C 沒有文件可改，文件那一項不計分、換算回 20 分，這對 C 有利。
- 「判斷」一節裡沒被任務用到的原則（ADR 怎麼寫、註解怎麼寫）只是沒證據證明有用，不是證明沒用；能檢查的已經做成檢查，其餘照 repo 既有的寫法。
- 不把規則放進單一 agent 專用的 hook（如 Claude Code 的 `.claude/hooks/`）：換用其他 agent 時跑不到，還要為各家工具各維護一套。所有檢查都走 `task check` 與 CI，檢查不到的用 `AGENTS.md` 跨 agent 處理。
- 要再加規則進 `AGENTS.md`，先試著做成檢查；做不成的，用同樣的方式 eval 過再留。
