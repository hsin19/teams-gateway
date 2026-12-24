# ADR 0015：API key 可以設成唯讀、限定對話

## 決定

- 建 API key 時可以限制它能做什麼，兩個互相獨立，都不給就跟以前一樣什麼都能做：
  - `readOnly`：不能發、改、刪訊息。
  - `chats`：只能碰列出的對話（thread id）。不收群名：群名會改，也可能重複。
- 唯讀用角色做（ADR 0011）：多一個 `send`，不是唯讀的 key 才有。發、改、刪的端點與 MCP 的 `send_message` 要求它。MCP 沒有權限的 tool 連列都不列出來。
- 限定對話用 principal 上的 claim 做，`ChatAccess` 判斷。每條看得到對話內容的路都要擋：
  - `/v1/chats/{id}/…`：掛在 route group 的 filter，之後加端點不會漏；碰不到的回 403。
  - `/v1/chats`、MCP `list_chats`：只列碰得到的。MCP 用群名找對話時也只在這裡面比對，候選清單不會洩漏別的群名。
  - `/v1/events`：沒指定 `chats` 就是碰得到的全部；指定了碰不到的回 403，不默默濾掉。`afterMessage` 給了別的對話的訊息，當成沒有這則：從那則之後補的話，補了多少就透露了它存不存在。
  - `/v1/messages/search`、MCP `search_messages`：只在碰得到的裡面找，指定了碰不到的一樣拒絕。
  - `/v1/webhooks`：登記時一定要指定 `conversationId`，而且碰得到。投遞時不用再查 key。
  - `/v1/messages/{id}/revisions`：碰不到的當成沒有（404）。
- 限制建好就不能改：要換就建一把新的、撤銷舊的。
- 發、改、刪都記一筆 log：哪把 key、哪個對話、哪則訊息。不記內容。

## 背景

- 原本任何一把 key 都能讀整個帳號的所有對話、用那個帳號發話。key 給 agent 用時，agent 讀的是別人寫的 Teams 訊息，裡面可能有要它照做的指示（prompt injection）；能不能發話只靠 agent 那邊自己關掉 `send_message`，gateway 沒有防線。
- 在 Teams 上看，relay、agent、程式發的都是同一個帳號，出事時分不出是誰發的。
- 欄位存 `ReadOnly`、不存 `CanSend`：既有的 key 升級後是 false，行為不變。
- 限定對話從 principal 算，不另外放進 `CurrentUser`：REST 的 handler 與 MCP tool 都直接拿得到 principal，兩邊同一套判斷。MCP 是 stateless（SDK 預設），每個請求都重新驗 key，不會有沿用舊權限的 session。

## 代價與注意

- 沒有 `chat` claim 就是不限。資料庫裡的清單萬一是空的（建 key 時會擋），認證時會給一個對不上任何對話的 claim，不會變成全部都能碰。（後來反過來：不限的 key 認證時會帶一個明講「全部」的 claim，什麼都沒帶就一個對話都碰不到。之後加新的認證方式忘了處理，結果是用不了，不是全部看得到。）
- `/v1/media` 不受 `chats` 限制：網址看不出是哪個對話的。要有網址才抓得到，網址本身在訊息裡，讀不到那個對話就拿不到。
- `chats` 是建 key 當下的清單，之後加入的新對話不會自動包含。
- 既有的 key 要自己換成有限制的，升級不會替它們收權限。
