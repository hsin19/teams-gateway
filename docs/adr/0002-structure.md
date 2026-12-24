# ADR 0002：專案內部結構（參考 eShop）

## 決定

借 [dotnet/eShop](https://github.com/dotnet/eShop) 單一服務（如 `Catalog.API`）的內部切法，但不照它拆多服務——teams-gateway 是一個服務。

| eShop（Catalog.API）                      | teams-gateway       | 內容                                                                                                                                                                                                                                                                                                                                                                         |
| ----------------------------------------- | ------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Apis/`                                   | `Apis/`             | Minimal API 端點模組，每個 `Map<Feature>(this IEndpointRouteBuilder)`                                                                                                                                                                                                                                                                                                        |
| `Services/`                               | `Teams/`            | 對 Teams 的 protocol client（auth / chatsvc / trouter）（後來收訊、回補、輪詢、慢更新這些把訊息同步進 DB 的流程與背景服務也長在這裡，已搬到 `Sync/`；`Teams/` 回到只放 protocol client，`Sync/` 依賴它、反過來不行；`Sync/` 後來改名 `Flows/`）                                                                                                                              |
| `Infrastructure/`                         | `Data/`             | EF Core DbContext、schema 建立（部署前不做 migration；後來導入了，見 ADR 0009）、health check（加密存機敏字串的 `SecureStore` 也在這裡）                                                                                                                                                                                                                                     |
| `Model/`                                  | `Model/`            | DTO（對外契約）；EF 實體留在 `Data/`（實作時沒開這個資料夾：對外 DTO 放 `packages/TeamsGateway.Contracts`，admin 專用的在 `Apis/AdminDtos.cs`）                                                                                                                                                                                                                              |
| `IntegrationEvents/`                      | `Events/`           | 內部事件（收到新訊息）+ 分派到 sink                                                                                                                                                                                                                                                                                                                                          |
| `Extensions/`（`AddApplicationServices`） | `Extensions.cs`     | 一個聚合器把所有服務註冊起來，`Program.cs` 只呼叫它（各資料夾的註冊在它自己的 `*Extensions.cs`（`AddGatewayDatabase`、`AddTeams`、`AddGatewayAuth`、`AddGatewayEvents`、`AddGatewaySync`、`AddGatewayMcp`、`AddGatewayApiDocs`），聚合器只放跨資料夾的設定並把它們串起來；新的服務註冊在它所在資料夾的那支，不要加回聚合器。OpenAPI / Scalar 的設定與文件快取在 `ApiDocs/`） |
| `CatalogOptions.cs`                       | `GatewayOptions.cs` | options pattern                                                                                                                                                                                                                                                                                                                                                              |

（slack-relay 後來也照同樣的想法分資料夾：`Gateway/` 是接 gateway 的 client 與事件來源、`Slack/` 是 Slack API client、payload 與 Socket Mode、`Formatting/` 是 Teams ↔ Slack 的文字轉換；轉送邏輯本身留在專案根目錄（後來搬進 `Flows/`，跟 gateway 的流程同名）。分層規則見 [`docs/layers.md`](../layers.md)。）

## 與 eShop 的差異（刻意）

- **事件匯流排**：eShop 用 RabbitMQ 做跨服務 integration event；我們是單一行程，用 `System.Threading.Channels` 的行程內 pub/sub 把「收到新訊息」分派給 sink（SSE / webhook / 之後的 ES）。要拆多服務或多實例時再換成真的 broker。（事件出入口抽象化、傳輸 infra 可替換的修正見 ADR 0006。）
- **API 版本**：eShop 用 `Asp.Versioning` + `NewVersionedApi`；我們先用 `/v1` route group，省一個相依，之後要多版本再換。
- **資料庫**：見 ADR 0001，SQLite + EF，單一實例。

## 對外介面（給 skills / 客戶端接）

- `/v1/*`：REST，帶 API key（`Authorization: Bearer tgw_...`）。列對話、讀訊息、發話。
- `/v1/events`：SSE 事件串流，訂閱者用 `chats=` 篩選、`Last-Event-ID` 補收。
- `/admin/*`：管理（匯入 cookie、建 API key、建 webhook 訂閱），帶 `X-Admin-Token`。（實作時 webhook 改由 API key 持有者在 `/v1/webhooks` 自己建、只看得到自己的。）（後來改成看角色：admin token 或 Cloudflare Access 登入的 super admin 都能用，見 ADR 0011。）
