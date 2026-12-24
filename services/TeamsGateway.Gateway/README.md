# TeamsGateway.Gateway

個人版 Microsoft Teams（teams.live.com）的 HTTP/SSE gateway。個人版沒有 bot API、webhook 或官方 API，
gateway 用一個專用帳號登入，對外提供 REST（列群組/讀/發）與即時事件串流（SSE）。

技術選型與結構見 `docs/adr/0001`、`0002`。執行期不需要瀏覽器（spike 證明，見 `spike/FINDINGS.md`）。

## 開發

本機只當開發環境（`docs/adr/0007`），用 AppHost 跑，聽 `localhost:5199`：

```
aspire start                          # 背景起 dashboard + gateway + slack-relay（aspire run 則掛在前景）
aspire logs gateway -t -f             # 看 log（帶時間）
aspire resource gateway rebuild       # 改了程式後重新編譯再起（restart 不會重新編譯）
aspire otel logs gateway              # structured log
aspire stop                           # 改了 AppHost.cs 或它的 appsettings.Local.json 要 stop 再 start
```

dashboard 不留歷史：要查更早「什麼時候發生」看 DB 的時間欄位（`MessageEvents.ComposeTime` / `ReceivedAt`、`PublishedEvents.PublishedAt`，Unix 毫秒），用唯讀模式開：`sqlite3 'file:.data/gateway.db?mode=ro'`。

AppHost 把 `Gateway:DataDir` 指到 repo 根目錄的 `.data/`（cookie / DataProtection key / SQLite，gitignored），admin token 從 `tools/TeamsGateway.AppHost/appsettings.Local.json` 的 `Gateway__AdminToken` 帶進來。單獨 `dotnet run --project services/TeamsGateway.Gateway` 也能跑，但這兩個要自己用 env 給，不然資料會落在專案目錄底下的 `.data/`。

`Microsoft.*` / `System.*` / `Polly` 只記 warning 以上（`appsettings.json` 的 `Logging:LogLevel`），其中單次嘗試逾時是 warning、整個請求逾時才是 error；要看 HTTP / EF 細節時，暫時把 `appsettings.Development.json` 的等級調成 `Information` 再重啟。

DB 用 `Gateway:Database:Provider` 切換（`docs/adr/0008`）：`Sqlite`（預設，`Gateway:DataDir` 裡的 `gateway.db`）或 `Postgres`（要給 `ConnectionStrings:gateway`，而且要 gateway 專用的資料庫）。本機要試 Postgres，就在 AppHost 的 `appsettings.Local.json` 設 `Gateway__Database__Provider=Postgres`，AppHost 會起一個 Postgres container。

DB schema 走 EF migration（`docs/adr/0009`），SQLite / Postgres 各一套（`Data/Migrations/`）：改了 model 就跑 `tools/db-migration.sh add <名稱>`，啟動時自動套用，DB 原地升級，登入 cookie 與 API key 都留著。

Mac 睡眠時 gateway 跟著暫停，醒來後輪詢 / 回補會把缺口補上並照樣發出，只是晚到。關掉「閒置自動睡眠」擋不住闔上螢幕的睡眠（`pmset -g log` 會看到 `Clamshell Sleep`）；要闔著也繼續跑，用 `sudo pmset -a disablesleep 1`（用電池時也不睡，帶出門前改回 `0`）。

## Bootstrap：綁定 Teams 帳號

第一次要把專用帳號的登入 cookie 匯進來（之後 gateway 自己換 token）。cookie 用 `spike/http_refresh.py export` 從已登入的瀏覽器 profile 匯出。

`/admin` 端點帶 `X-Admin-Token`（設定 `Gateway:AdminToken`，可用 env `Gateway__AdminToken`；從外面登入見下方〈認證與角色〉）：

```
curl -X PUT  -H "X-Admin-Token: $TOKEN" --data-binary @login_cookies.json  $BASE/admin/login-cookies
curl -X POST -H "X-Admin-Token: $TOKEN"                                     $BASE/admin/auth/refresh   # 換一次 token 驗證
curl -X POST -H "X-Admin-Token: $TOKEN" -H "Content-Type: application/json" -d '{"name":"client"}' $BASE/admin/api-keys       # 建 API key，回的 apiKey 只出現一次
```

## 認證與角色

端點只看角色（ADR 0011）：`/admin` 要 `admin`，`/v1`、`/mcp` 要 `api`，其中發、改、刪訊息另外要 `send`；`/health`、`/alive`、`/version`、`/scalar`、`/openapi` 不用。
每種身分怎麼來、拿到什麼角色：

| 身分                       | 怎麼帶                                                                                     | 角色                                        |
| -------------------------- | ------------------------------------------------------------------------------------------ | ------------------------------------------- |
| API key                    | `Authorization: Bearer tgw_…`（或 `X-Api-Key`）                                            | `api`，不是唯讀的再加 `send`                |
| admin token                | `X-Admin-Token`，等於 `Gateway:AdminToken`（沒設就不認）                                   | `admin`                                     |
| Cloudflare Access 登入的人 | Cloudflare 放行後附上的 `Cf-Access-Jwt-Assertion`（`Gateway:CloudflareAccess` 沒設就不認） | email 在 `Gateway:SuperAdmins` 就是 `admin` |

沒有身分 401，有身分但沒有那個角色 403。admin token 與 Cloudflare Access 都沒設定的話，沒有人能用 `/admin`。

### API key 的權限

建 key 時可以收窄（ADR 0015），都不給就是全部對話、可讀可發：

```
curl -X POST -H "X-Admin-Token: $TOKEN" -H "Content-Type: application/json" $BASE/admin/api-keys \
  -d '{"name":"agent","readOnly":true,"chats":["19:…@thread.v2"]}'
```

- `readOnly`：不能發、改、刪訊息，MCP 也看不到會寫的 tool。給 agent 的 key 建議設：agent 會讀到別人寫的訊息，可能被裡面的指示騙去發話。
- `chats`：只能碰這些對話（thread id，用 `GET /v1/chats` 查）；別的對話讀、發、事件串流都不行，webhook 要指定 `conversationId`。
- 建好不能改：建一把新的換上去，再 `DELETE /admin/api-keys/{id}` 撤銷舊的。`GET /admin/api-keys` 看得到每把的限制。
- 每次發、改、刪都記一筆 log（`API key <名稱> (<id>) sent message <訊息 id> in <對話 id>`）：Teams 上都是同一個帳號，要靠它分出是誰發的。

### Cloudflare Access

gateway 放在 Cloudflare Access 後面時，Cloudflare 負責登入、確認是誰，gateway 驗它附上的 JWT、對照名單給角色。

| 設定                                | 說明                                                                                     |
| ----------------------------------- | ---------------------------------------------------------------------------------------- |
| `Gateway:CloudflareAccess:Issuer`   | team domain，例如 `https://<team>.cloudflareaccess.com`。沒設 = 不認這種身分             |
| `Gateway:CloudflareAccess:Audience` | Access application 的 AUD tag。設了 Issuer 就必填，缺了 gateway 起不來                   |
| `Gateway:SuperAdmins`               | 是 admin 的 email（list，env 是 `Gateway__SuperAdmins__0`…，不分大小寫）。跟登入方式無關 |

Access 那邊建一個 self-hosted application 涵蓋要登入的路徑（例如 `/admin`），policy 只要確認是誰（例如任何登入者都放行）就好，名單由 gateway 管。

登入 cookie 以 DataProtection 加密後存進 DB（`SecureValues` 表），key 在 `.data/keys/`（用 Postgres 時也還是在檔案，備份要兩邊一起）；skypetoken 只放記憶體，重啟後用 cookie 重換。

## 部署注意

image、副本數與必要設定見根目錄 README〈部署〉。

- **對外只開 `/v1`、`/mcp`**：gateway 本身是明文 HTTP（容器裡聽 8080），admin token、API key、訊息內容都是明文，前面一定要有 TLS（反向代理或 tunnel）。`/admin` 不要直接對外，bootstrap、建 key 在部署環境內部打（用 Cloudflare Access 的話可以放在它後面，見〈認證與角色〉）。API key 給用得到的最小權限（見〈API key 的權限〉），對外的路徑最好再加一層存取控制。
- **用 Cloudflare Access 時**：gateway 只驗 JWT 本身，除了經過 Cloudflare 之外不要有別的對外入口，不然拿到一張有效 JWT 的人可以繞過 Access 直接重放到它過期。
- **`/data` 等於帳號本身**：登入 cookie、webhook secret 用 DataProtection 加密，但解密用的 key（`/data/keys`）就在同一個 volume、沒再加密：拿到 volume（用 Postgres 時再加上 DB）就拿得到 Teams 帳號。權限、備份要當密碼看待。
- **對外連線**：要連得到 `login.live.com`、`teams.live.com`（chatsvc）、`*.trouter.skype.com`（WebSocket），受限網段要先開白名單。
- **發話的顯示名**：經 gateway 發出的訊息（`POST /v1/chats/{id}/messages`、MCP `send_message`、relay 從 Slack 發）在 Teams 上顯示 `Gateway:DisplayName`（預設 `teams-gateway`），不是帳號本名；讀回來時發話者名字也是它（`/v1` 的 `fromName`、MCP `read_messages`）。要認出「是不是綁定帳號自己發的」看 `from` 是否等於 `/v1/status` 的 `accountMri`，不要只比名字：從 Teams 用戶端直接發的會是本名。
- **health**：`/health`（含 DB）、`/alive` 不需要認證，只回 `Healthy` / `Unhealthy`，不帶細節。`/version` 也不需要認證，回版本與 7 碼 commit。

## 訂閱哪些對話（範圍）

gateway **只追 / 存訂閱中的對話**（Trouter 會推帳號的所有對話，但只有訂閱的會入庫、才會進 SSE / webhook）。
訂閱時會同步回補一段歷史（預設 7 天，`Gateway:BackfillDays`，只存不發）；重啟 / 睡眠後也會補停機期間的缺口並發出。缺口從每個對話的水位線（`SyncedThrough`，最後一次完整同步到的時間）算起，只有回補 / 輪詢這種整段抓的會推進它；重新訂閱時歸零，沒追的那段不會被當成漏接發出。

```
curl -X PUT    -H "X-Admin-Token: $T" -H "Content-Type: application/json" -d '{"chat":"General Chat"}' $BASE/admin/subscriptions  # chat 可給 id 或群名
curl           -H "X-Admin-Token: $T"                                        $BASE/admin/subscriptions  # 列訂閱
curl -X DELETE -H "X-Admin-Token: $T"  $BASE/admin/subscriptions/<id>                                    # 取消（保留已存歷史）
```

**編輯 / 刪除**：訊息 `version` 在編輯時遞增。同 id、version 更大而且看得到的內容（文字 / 附件 / 刪除標記）有變 = 被編輯 / 刪除，gateway 會更新 DB 的內容與 `Edited` / `Deleted` 標記並重發事件。覆蓋前先把舊版本存進 `MessageRevisions` 表（`MessageEvents` 永遠是最新版，`MessageRevisions` 是編輯歷史），所以改過的訊息也看得到被改掉前的內容。推播不一定帶每個編輯，所以還有「慢更新」：每 `Gateway:ReconcileMinutes`（預設 15）分重掃訂閱對話近 `ReconcileWindowHours`（預設 24）小時的訊息，把漏接的編輯 / 刪除補上。

**表情**：有人按 / 收回表情時 Teams 也會讓 `version` 往上跳，但內容沒變，不當編輯（不留 revision、不重發 `message`），改比對前後兩版發 `reaction` 事件。晚到的訊息（例如睡眠後才被輪詢 / 回補抓到）第一次看到時就已經掛著的表情，會接在那則 `message` 之後一起發出，不會因為沒有前一版可比而漏掉。

**輪詢保險**：Trouter 推播是主路徑，但另外每 `Gateway:PollSeconds`（預設 20）秒抓一次各訂閱對話最近 15 分鐘的訊息，把漏推的新訊息照時間順序補發（最近 10 秒內的先留給推播，避免搶先誤判）。水位線落後超過 15 分鐘（停機、Mac 睡眠）時，輪詢改成從水位線整段回補。凡是靠輪詢 / 慢更新 / 啟動回補才抓到的新訊息都會記 warning（輪詢 / 慢更新補到的是 `Trouter missed a message, caught by poll|reconcile`，整段回補補到的是 `Missed while down, caught by backfill`），可以拿來觀察推播可靠度。Mac 睡眠期間發的訊息醒來後也是輪詢補到、記同一個 warning，不代表推播壞了——對照 `pmset -g log` 的睡眠時間判斷。

**Metrics**（meter `TeamsGateway.Gateway`，隨 ServiceDefaults 的 OpenTelemetry 匯出；設了 `OTEL_EXPORTER_OTLP_ENDPOINT` 才會送出去）：

| 指標                               | 說明                                                                                                                                                                                                                |
| ---------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `teams_gateway.messages.delivered` | 發給訂閱者的訊息數，tag `source`（trouter / poll / reconcile / backfill）、`change`（new / edit）、`sender`（self / others）                                                                                        |
| `teams_gateway.messages.skipped`   | 訂閱中的對話推來、但類型不支援所以沒收的訊息數，tag `type`（Teams 的 `messagetype`）。只收 `Text` 與 `RichText/Html`；`ThreadActivity/*` 是加人、改群名，其他的（語音、卡片之類）每種第一次出現時另外記一筆 warning |
| `teams_gateway.push.latency`       | Trouter 推到的新訊息從發送到收到的秒數，tag `sender`                                                                                                                                                                |

推播健不健康看 `sender=others` 的 `source` 分布：正常幾乎都是 `trouter`，`poll` 變多（扣掉睡眠醒來補的）就是推播壞了（自己帳號的訊息不管怎樣都會推來，不能拿來判斷）。開發時 dashboard 的 Metrics 頁就看得到。沒有後端時直接看行程內的值（`dnx dotnet-counters ps` 找 PID；counter 顯示的是每秒增量）：

```
dnx dotnet-counters monitor -p <pid> --counters TeamsGateway.Gateway
```

## 對外 API（給 skills / client / slack-relay 接）

API 文件在 `/scalar`（OpenAPI 文件 `/openapi/v1.json`），根目錄 `/` 會轉過去。

帶 `Authorization: Bearer tgw_...`：

| 端點                                                                           | 說明                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GET /v1/status`                                                               | Teams 登入健不健康（`teamsAuth`：`ok` / `failed`，relay 拿來告警），與綁定帳號的 MRI（`accountMri`：訊息的 `from` 等於它就是經這個帳號發的；還沒換到 token 時是 null）                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `GET /v1/chats`                                                                | 列對話                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `GET /v1/chats/{id}/messages?limit=&cursor=`                                   | 讀訊息（`cursor` 用上一頁回的 `nextCursor` 往更舊翻）                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| `POST /v1/chats/{id}/messages` `{"text":"..."}` 或 `{"html":"..."}`            | 發話：`html` 以 `RichText/Html` 送（呼叫端自己跳脫）。選填 `clientMessageId`（數字；這則的事件會帶著它，用來認出自己發的）、`replyToId`（送成那則的引用回覆，要是 gateway 收過、同一個對話的訊息）。回 `clientMessageId` 與 Teams 給新訊息的 `messageId`                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `PUT /v1/chats/{id}/messages/{messageId}` `{"text":"..."}` 或 `{"html":"..."}` | 改綁定帳號自己發的那則：整則換掉，原本是引用回覆的話要再帶 `replyToId`（不帶就變成普通訊息）。回 204；沒有這則回 404、已經刪了回 409。重送安全，編輯照常從事件串流推回來                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `DELETE /v1/chats/{id}/messages/{messageId}`                                   | 刪綁定帳號自己發的那則。回 204，刪過的再刪也是 204；沒有這則回 404。刪除照常從事件串流推回來                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `GET /v1/messages/{id}/revisions`                                              | 一則訊息的編輯歷史：`current`（目前版本）+ `revisions`（被取代的舊版本，由舊到新，含 `content` / `superseded_at`）                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `GET /v1/messages/search?q=&chats=&sender=&since=&until=&limit=&cursor=`       | 在存下來的訊息裡找字（ADR 0016）：`q` 用空白分開的詞都要出現（最多 20 個，超過回 400），子字串比對、不分大小寫與全形半形，含附件檔名、不含引用；`sender` 給名字的一部分（不分大小寫）或 MRI；新的在前，`nextCursor` 往更舊翻。只涵蓋訂閱中的對話、訂閱時回補的那段之後的訊息，刪掉的不列                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `GET /v1/media?url=<圖片網址>`                                                 | 代抓訊息裡的圖：內嵌圖片與附件預覽圖（`*.asm.skype.com`，要 Teams 登入才拿得到），以及只放在 OneDrive、沒有預覽圖的附件（`https://1drv.ms` 分享連結，照沒登入的瀏覽器匿名抓原檔，見 `spike/FINDINGS.md`〈OneDrive 分享檔〉）；只接受這兩種網址                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `GET /v1/events?chats=<id>,<id>`                                               | **SSE** 即時事件串流（像 Slack Socket Mode）；`chats` 省略 = 全部。事件兩種：`event: message`（新訊息 / 編輯 / 刪除，`MessageDto`）、`event: reaction`（有人按 / 收回表情，`ReactionDto`：誰、哪個表情、還剩幾個人）。`data` 是 DTO 的欄位再加 `schemaVersion`（目前 1）與 `raw`（Teams 原始訊息 JSON），照 DTO 解析的可以忽略它們。SSE `id` 是事件序號（不是訊息 id，編輯會沿用訊息 id）；重連帶 `Last-Event-ID`（上次收到的 `id`）會先補回斷線期間發過的事件（保留 `Gateway:EventRetentionDays`，預設 7 天）；訂閱者重啟、沒留序號時可帶 `afterMessage=<Teams 訊息 id>`（最後處理的那則），從它第一次發出之後補（之後的編輯也會重送，照 `version` 去重）。閒置時每 `Gateway:SseHeartbeatSeconds`（預設 20）秒送 `: ping` 心跳，訂閱者可據此判斷連線半死；API key 被撤銷時會斷線 |
| `POST /mcp`                                                                    | **MCP** server（Streamable HTTP），給 agent 用；時間預設用 `Gateway:McpTimeZone`（預設 UTC，給 offset 如 `+08:00`；部署的 image 沒有時區資料，IANA 名稱查不到）。工具清單、輸出格式與接法見 [`docs/mcp.md`](../../docs/mcp.md)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `POST/GET/DELETE /v1/webhooks`                                                 | 登記 / 列 / 刪 webhook；只收登記之後的事件，body 跟 SSE 的 `data` 一樣。header：`X-TeamsGateway-Event`（`message` / `reaction`）、`X-TeamsGateway-Seq`（事件序號）、`X-TeamsGateway-Schema-Version`，有設 secret 再帶 `X-TeamsGateway-Signature: sha256=<hmac>`。每個 webhook 有自己的游標，依序送、回 2xx 才推進；失敗就退避（5 秒起、最多 5 分鐘）重送同一筆，所以可能重複，照 `X-TeamsGateway-Seq` 去重。落後超過 `Gateway:EventRetentionDays` 還送不出去就停用，要恢復就重新登記。目標只能是 http(s)，預設不能打 loopback / 私有網段（訂閱者在同機 / 同網段 / 同 docker 網路時設 `Gateway:WebhookAllowPrivateNetworks=true`），link-local（雲端 metadata）一律不行；不跟 redirect                                                                                             |

即時推播由背景的 Trouter 連線收進來，跟輪詢 / 回補 / 慢更新一樣經過變更偵測，要發的事件跟訊息同一個交易寫進內部事件 log（`PublishedEvents`），commit 之後通知 SSE 連線與各 sink 從自己的游標往後讀（`docs/adr/0006`）。自己發的訊息也會推回來（`from` 是自己）。

事件 log 至少留 `Gateway:EventRetentionDays`（預設 7）天，超過的要等所有啟用中的 sink 都送過才清；SSE 的游標在 client，斷線比保留期還久就從現在開始收。sink 用 `Gateway:Sinks:<名稱>:Enabled` 開關（只有 `Webhook`，沒設 = 開）。

```
curl -N -H "Authorization: Bearer $KEY" "$BASE/v1/events?chats=19:...@thread.v2"
```
