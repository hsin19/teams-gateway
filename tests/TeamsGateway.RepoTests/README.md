# TeamsGateway.RepoTests

把這個 repo 的寫法、分層與文件規則做成會自己失敗的測試（見 [ADR 0014](../../docs/adr/0014-checks-over-agent-instructions.md)）；不啟動服務，由 `task test:repo` 與 CI 執行。每條測試的失敗訊息都寫了為什麼與怎麼改。

| 測試檔                       | 檢查內容                                                                                                                                                                                                                                                      |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `SourceConventionTests.cs`   | Roslyn parser 版本、runtime 字串用英文、無子類別的 class 要 `sealed`、wire DTO 用 `record` 並註冊進 `ContractsJsonContext`、`PublishedEvents` 只經 `MessageIngestor` 寫入、服務內資料夾單向分層、測試名稱為英文底線句子、測試 DB 經 `TestDb` / `TestDatabase` |
| `DocsConventionTests.cs`     | ADR 命名與連號並收錄在根 `README.md`、文件裡的 repo 路徑與相對連結存在、workflow 與腳本輸出用英文                                                                                                                                                             |
| `DocumentedDefaultsTests.cs` | README 寫的 `Gateway:*` / `Relay:*` 設定預設值與 options 類別初始值一致                                                                                                                                                                                       |
| `DependencyTests.cs`         | 多餘的 NuGet 引用：上游已經跟上的定版、沒有程式用到的套件、沒有專案引用的 `PackageVersion`。定版那條只在本機跑、CI 跳過：上游跟上的升級 PR 不該被擋下來等人清理                                                                                               |
| `NextVersionTests.cs`        | `tools/next-version.sh` 的行為（`fix` 馬上發、其他滿 7 天發、升 minor／patch、breaking change 失敗）                                                                                                                                                          |
| `AdrCheckTests.cs`           | `tools/check-adr-append-only.sh` 的行為（追加、括號修正、dprint 排版、改寫／刪檔／改名、同 PR 新 ADR）                                                                                                                                                        |
| `VersionCouplingTests.cs`    | 要一起升的版本有沒有對上：.NET（TFM、SDK、relay 的 AOT 編譯 image）、Ubuntu 代號（編譯與執行的 image）、EF Core 與 `dotnet-ef`、`Aspire.Hosting.*`、各 workflow 的 dprint、Roslyn 與 SDK 的編譯器                                                             |
