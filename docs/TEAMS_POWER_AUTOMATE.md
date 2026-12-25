# Microsoft Teams Power Automate 橋接設定指南（AnnaHub）

免 IT 管理員 Entra App 審批、免 Power Automate Premium 授權、且**零郵件污染**的企業 M365 Teams 雙向橋接設定。

透過 Power Automate 標準免費連接器（`Microsoft Teams - 发送 Microsoft Graph HTTP 请求` + `Office 365 Users` + 個人版 `OneDrive`）作為雲端中繼，再由 AnnaHub 內建的 `TeamsHubAdapter` 透過 `rclone` 或 `abraunegg/onedrive` Docker 容器同步，即可在 **Web / UWP / Windows Phone / Android 翻蓋機** 統一收發公司 Teams 訊息。

---

## 直接匯入模板（已去識別化）

倉庫已內附 **8** 條實機驗證通過且完全去識別化的 Power Automate 匯出包（已移除個人信箱、用戶 ID、租戶 ID、OneDrive `folderId` 與測試對話 ID），可直接至 Power Automate **`我的流 → 导入 → 导入包（旧版）`** 匯入並重新綁定連接器即可使用：

| 用途 | 模板檔案 | 匯入顯示名稱 | 建議設定／注意事項 |
|---|---|---|---|
| **即時抓取單條訊息＋圖片**（OneDrive 推薦） | [power-automate/teams-fetch-inbox-realtime.zip](power-automate/teams-fetch-inbox-realtime.zip) | `AnnaHub Teams Fetch Inbox (OneDrive)` | 僅拉取新增的單條訊息、`hostedContents` 與 SharePoint 附件圖寫入 `/AnnaTeamsBridge/inbox/`（讀完自動刪）；建議搭配 `OneDrive Docker`（WebSocket + `inotify`） |
| **SFTP 直傳即時收訊**（免 OneDrive 延遲） | [power-automate/teams-fetch-sftp-realtime.zip](power-automate/teams-fetch-sftp-realtime.zip) | `AnnaHub Teams Fetch Inbox (SFTP)` | 使用免費標準 **`SFTP - SSH`** 連接器直傳 `/AnnaTeamsBridge/inbox/`（先文字、後補圖），適合有固定公網 TCP 埠／VPS 反向隧道的環境 |
| **定時全量抓取＋內嵌圖片**（補漏） | [power-automate/teams-fetch-scheduled.zip](power-automate/teams-fetch-scheduled.zip) | `AnnaHub Teams Fetch Scheduled (Fallback)` | 預設每 90 分鐘跑一次並抓 `hostedContents/{id}/$value`；兩層 `Foreach` 已設 **並行度 = `1`** 防止變數競爭 |
| **舊版即時覆寫 `msgs/`**（相容保留） | [power-automate/teams-fetch-realtime.zip](power-automate/teams-fetch-realtime.zip) | `AnnaHub Teams Fetch Legacy (msgs)` | 直接覆寫 `msgs/`，僅保留給舊部署相容；新部署請優先使用 `teams-fetch-inbox-realtime.zip` |
| **按需下載非圖片附件 Webhook**（`file.resolve`） | [power-automate/teams-fetch-file-webhook.zip](power-automate/teams-fetch-file-webhook.zip) | `AnnaHub Teams Fetch File Webhook` | 保留 `manual` + `Do_Not_Remove_FlowIL` 免 Premium；僅需 `OneDrive` 與 `SharePoint` 連線；點開 PDF／ZIP／XLSX 等附件卡片時才抓進 `/AnnaTeamsBridge/files/{requestId}.bin`（失敗寫 `.err` 快速失敗） |
| **Webhook 加速發送＋附件上傳**（推薦） | [power-automate/teams-send-webhook.zip](power-automate/teams-send-webhook.zip) | `AnnaHub Teams Send Webhook` | 保留 `manual` + `Do_Not_Remove_FlowIL` 免 Premium；帶 `fileName`/`fileBase64`（上限 15 MB）時自動經 `OneDrive for Business` 上傳、`CreateShareLinkV2`（扁平 `id`/`type`/`scope` 參數）並附掛 `reference` 附件，否則直接送出 `graphBody` |
| **OneDrive Outbox 發送**（備用） | [power-automate/teams-send-onedrive.zip](power-automate/teams-send-onedrive.zip) | `AnnaHub Teams Send (OneDrive Outbox)` | 匯入後**務必重新選擇**自己的 `/AnnaTeamsBridge/outbox` 資料夾 |
| **同步聯絡人頭像** | [power-automate/teams-avatar-sync.zip](power-automate/teams-avatar-sync.zip) | `AnnaHub Teams Sync Avatars` | 使用 `Office 365 Users → 获取用户照片 (V2)`（Teams 連接器不開放 `/users/{id}/photo/$value`），建議每 12–24 小時跑一次 |

> **安全提醒**：`teams-send-webhook.zip` 與 `teams-fetch-file-webhook.zip` 匯入並儲存後產生的 URL 含有 `sig=...` 密鑰，切勿貼到公開群組或提交至 Git。

### 推薦組合

- **家用／浮動 STUN 埠（維護成本最低）**：`OneDrive Docker` + `teams-fetch-inbox-realtime.zip` + `teams-send-webhook.zip` + `teams-fetch-file-webhook.zip` + `teams-fetch-scheduled.zip`（低頻補漏）+ `teams-avatar-sync.zip`。
- **固定公網 VPS / 反向隧道（最低收訊延遲）**：將 `teams-fetch-inbox-realtime.zip` 換為 `teams-fetch-sftp-realtime.zip` 並啟用 `sftp` Docker profile。

---

## 架構概覽

```text
[公司 M365 Teams]
   ▲  │
   │  ├─ Flow 1 (重复 / 每 1 分钟)
   │  │   ├─ GET /v1.0/me/chats?$expand=lastMessagePreview&$top=15
   │  │   │     └─ 寫入 OneDrive /AnnaTeamsBridge/chats.json
   │  │   └─ 应用到每一个 (value)
   │  │         └─ GET /v1.0/me/chats/{id}/messages?$top=15
   │  │               └─ 寫入 OneDrive /AnnaTeamsBridge/msgs/{sanitizedId}.json
   │  │
   │  ├─ Flow 2A (預設 / 当创建文件时 /AnnaTeamsBridge/outbox)
   │  │   ├─ 分析 JSON (json(...) 轉物件)
   │  │   └─ POST /v1.0/me/chats/{chatId}/messages  (Body = graphBody)
   │  │
   │  └─ Flow 2B (選配加速 / 当收到 Teams Webhook 请求时)
   │      └─ POST /v1.0/me/chats/{chatId}/messages  (Body = graphBody)
   │
[個人 OneDrive: /AnnaTeamsBridge] ◀── rclone ──▶ [AnnaHub TeamsHubAdapter] ◀── /ws ──▶ [Web / UWP / WP / Android]
```

---

## 步驟一：建立 Flow 1（抓取對話與訊息）

建立一條 **`计划的云端流（Scheduled cloud flow）`**：

1. **重复（Recurrence）**
   - **间隔**：`1`
   - **频率**：`分钟`
2. **Microsoft Teams → 发送 Microsoft Graph HTTP 请求**
   - **URI**：`https://graph.microsoft.com/v1.0/me/chats?$expand=lastMessagePreview&$top=15`
   - **方法**：`GET`
   - **高级参数 → Content-Type**：`application/json`
3. **OneDrive → 创建文件**
   - **文件夹路径**：`/AnnaTeamsBridge`
   - **文件名**：`chats.json`
   - **文件内容**：插入上一步 **`发送 Microsoft Graph HTTP 请求`** 的動態內容 **`body`**
4. **应用到每一个（Apply to each）**（選配，但建議開啟以取得完整近期訊息）
   - 輸入選擇步驟 2 輸出的 **`value`** 陣列
   - 子動作 4a：**Microsoft Teams → 发送 Microsoft Graph HTTP 请求 1**
     - **URI**：`https://graph.microsoft.com/v1.0/me/chats/@{items('Apply_to_each')?['id']}/messages?$top=15`
     - **方法**：`GET`
     - **高级参数 → Content-Type**：`application/json`
   - 子動作 4b：**OneDrive → 创建文件 1**
     - **文件夹路径**：`/AnnaTeamsBridge/msgs`
     - **文件名**：使用表達式替換非法字元後加上 `.json`：
       ```text
       @{replace(replace(items('Apply_to_each')?['id'], ':', '_'), '@', '_')}.json
       ```
     - **文件内容**：插入子動作 4a 的動態內容 **`body`**

> **提示**：請先在個人 OneDrive 手動建立 `/AnnaTeamsBridge`、`/AnnaTeamsBridge/msgs` 與 `/AnnaTeamsBridge/outbox` 三個資料夾。

### （選配）接收 Teams 內嵌圖片（`hostedContents`）

`TeamsHubAdapter` 已支援解析每則訊息內的 `hostedContents` 陣列（內含 Base64 `contentBytes` 與 `contentType`），自動轉存至媒體快取並顯示為圖片氣泡。若要啟用，請在 Flow 1 的子動作 `4a` 之後：
1. 對含 `<img` 的訊息呼叫 `GET https://graph.microsoft.com/v1.0/me/chats/{chatId}/messages/{messageId}/hostedContents`。
2. 將回傳的 `value` 陣列附加到該訊息物件的 `hostedContents` 欄位再寫入 `/AnnaTeamsBridge/msgs/{sanitizedId}.json`。

若未設定此步驟，入站圖片仍會安全顯示為 `[image]` 文字。

### （選配）接收 Teams 附件檔案／圖片（`attachments` / `attachmentContents`）

Teams 有兩種傳圖方式：
- **貼上截圖／內嵌圖片**：放在 `body.content` 的 `<img src="../hostedContents/.../$value">` 與 `hostedContents[]`，上方流程已可直接顯示。
- **迴紋針／拖放上傳的圖片或檔案**：Teams 會把檔案傳到發送者的 **OneDrive for Business / SharePoint**（例如 `/Microsoft Teams Chat Files/Anna_TD_SSR4+.png`），訊息 JSON 只會留 `attachments[].contentType = "reference"` 與需要 M365 OAuth 驗證的 `contentUrl`，**不會**出現在 `hostedContents[]`；AnnaHub 無法直接無憑證抓 `sharepoint.com` 網址，所以未帶內容前會顯示 `[attachment: 檔名]`。

`TeamsHubAdapter` 已支援自動讀取附件內容（支援 `attachments[]` 內嵌欄位或額外 `attachmentContents[]` 陣列，同時相容 `contentBytes`、`$content` 以及 Power Automate 的 `content: { "$content-type", "$content" }` 結構）：
- **圖片**：轉存 `/media/` 並顯示為圖片氣泡，自動移除重複的 `[attachment: 檔名]` 文字。
- **非圖片檔案**：轉存 `/media/` 並顯示為可下載檔案卡片。

在 Power Automate（`teams-fetch-inbox-realtime.zip`）中可透過標準免費連接器抓取位元組（免 Premium 授權）：
1. 判斷條件改為同時檢查 `contains(body.content, '<img')` 與 `greater(length(body('获取单条消息')?['attachments']), 0)`。
2. 針對 `attachments[]` 中 `contentType == 'reference'` 且有 `name`／`contentUrl` 的項目：
   - **自己發送的附件**：使用 **`OneDrive for Business → 使用路径获取文件内容`**，路徑 `/Microsoft Teams Chat Files/@{item()?['name']}`。
   - **同事發送的附件**：使用 **`SharePoint → 向 SharePoint 发送 HTTP 请求`**（或 `Get file content using path`），依 `contentUrl` 指向對方的個人 SharePoint 站點讀取 `$value`。
3. 將抓到的項目追加進陣列變數 `attOut`：
   ```json
   { "id": "@{item()?['id']}", "name": "@{item()?['name']}", "content": "@{body('使用路径获取文件内容')}" }
   ```
4. 寫入 `/AnnaTeamsBridge/inbox/` 時用 `setProperty(..., 'attachmentContents', variables('attOut'))` 一併附帶即可。

> **注意**：Teams 連接器的「发送 Microsoft Graph HTTP 请求」僅開放 `/teams`、`/me`、`/users` 白名單，**不支援** `/shares/{id}/driveItem/content`，請改用原生 OneDrive for Business / SharePoint 連接器。

### （選配）同步 Teams 聯絡人頭像（`avatars/`）

`TeamsHubAdapter` 已支援自動讀取 `/AnnaTeamsBridge/avatars/` 內的使用者頭像並存入永久頭像區（`avatar_*`）：
1. 建立一條低頻率（例如每 12–24 小時）的 `计划` 流，或直接匯入 [teams-avatar-sync.zip](power-automate/teams-avatar-sync.zip)。
2. 呼叫 `GET https://graph.microsoft.com/v1.0/me/chats?$expand=members&$top=50`，以陣列變數 `seenUsers` 去重。
3. 使用 **`Office 365 Users → 获取用户照片 (V2)`** 取得頭像（註：Teams 連接器的 Graph HTTP 動作會拒絕 `/users/{id}/photo/$value` 並回傳 `400 BadRequest`）。
4. 將回傳內容存為 `/AnnaTeamsBridge/avatars/{userId}.jpg`（`创建文件` 的 Run After 僅勾選「成功」），並在下方加一個 **`编辑 (Compose)`**（Run After 勾選全部 4 種狀態）以免無頭像帳號中斷迴圈。

> 若尚未設定 `avatars/` 同步，Web 版會自動使用依名稱雜湊產生的彩色圓形首字母頭像。

### （選配）Flow 1B：事件驅動輕量 `inbox/` 快速收訊

`TeamsHubAdapter` 已內建每 **8 秒** 輪詢輕量 `/AnnaTeamsBridge/inbox/` 資料夾（讀取完自動刪除，維持空資料夾幾乎零流量）：
1. 建立一條 **`自动化的云端流`**：
   - **觸發器**：`Microsoft Teams` → **`当向聊天或频道添加新消息时（When a new chat message is added）`**
   - **動作 1**：`Microsoft Teams` → **`获取消息详细信息（Get message details）`**
   - **動作 2**：`OneDrive` → **`创建文件`**
     - 路徑：`/AnnaTeamsBridge/inbox`
     - 檔名：`@{utcNow('yyyyMMddHHmmssfff')}_@{triggerBody()?['messageId']}.json`
     - 內容：動作 1 的完整訊息 JSON（也可沿用 `hostedContents/{id}/$value` 附加圖片）。
2. 可與原本 Flow 1（全量補漏，可調慢至每 5–15 分鐘）並行使用，互不衝突。

### （選配）Flow 1C：事件驅動即時更新 `msgs/` 與 `chats.json`（搭配低頻 Flow 1）

若希望沿用 `msgs/` 與 `chats.json` 結構、但不想讓 Flow 1 每分鐘空跑輪詢，可將 Flow 1 調慢至 **30 分鐘**（或保持關閉、僅於首次空白部署時手動執行一次補歷史），並另外建立一條 **`自动化的云端流`**：

1. **觸發器**：`Microsoft Teams` → **`在添加新的聊天消息时（When a new chat message is added）`**
2. **循环：`应用到每一个`（輸入 `triggerBody()?['value']`）**
   - 點開 **`设置`** → 開啟 **`并发控制`** → 並行度設為 **`1`**（避免連發訊息同時覆寫同一個 OneDrive 檔案衝突）。
   - 子動作 2a：**`Microsoft Teams` → `发送 Microsoft Graph HTTP 请求`**
     - **URI**（表達式 `fx`）：
       ```text
       concat('https://graph.microsoft.com/v1.0/me/chats/', item()?['conversationId'], '/messages?$top=15')
       ```
     - **方法**：`GET`
     - **Content-Type**：`application/json`
   - 子動作 2b：**`OneDrive` → `创建文件`**
     - **文件夹路径**：`/AnnaTeamsBridge/msgs`
     - **文件名**（表達式 `fx`）：
       ```text
       concat(replace(replace(item()?['conversationId'], ':', '_'), '@', '_'), '.json')
       ```
     - **文件内容**：插入子動作 2a 的動態內容 **`body`**
3. **在 `应用到每一个` 外面（正下方）新增 2 個動作刷新 `chats.json`**（確保新群／首次私聊立刻出現在 AnnaHub 左側列表，且每批訊息只刷 1 次）：
   - 動作 3a：**`Microsoft Teams` → `发送 Microsoft Graph HTTP 请求 1`**
     - **URI**：`https://graph.microsoft.com/v1.0/me/chats?$expand=lastMessagePreview&$top=15`
     - **方法**：`GET`
     - **Content-Type**：`application/json`
   - 動作 3b：**`OneDrive` → `创建文件 1`**
     - **文件夹路径**：`/AnnaTeamsBridge`
     - **文件名**：`chats.json`
     - **文件内容**：插入動作 3a（`发送 Microsoft Graph HTTP 请求 1`）的動態內容 **`body`**

> **與 Flow 1 的搭配建議**：請**保留**原本的 Flow 1（勿刪除）。改為每 **30 分鐘** 執行一次（每天僅 48 次），用於冷啟動補齊歷史訊息及漏觸發兜底；若想徹底零空跑，也可保持 Flow 1 關閉，僅於第一次使用空白 OneDrive 部署時手動執行一次。

---

## 步驟二：建立 Flow 2（發送訊息回 Teams）

建立一條 **`自动化的云端流（Automated cloud flow）`**：

1. **OneDrive → 当创建文件时（When a file is created）**
   - **文件夹**：`/AnnaTeamsBridge/outbox`
   - **高级参数 → 增加子文件夹**：`否`
   - **高级参数 → 推断内容类型**：`是`
2. **数据操作 → 分析 JSON（Parse JSON）**
   - **Content**：使用表達式 `json(string(triggerBody()))`（避免 OneDrive 檔案以 `application/octet-stream` 觸發導致型別錯誤）
   - **Schema**：
     ```json
     {
       "type": "object",
       "properties": {
         "chatId": { "type": "string" },
         "text": { "type": "string" },
         "graphBody": { "type": "object" }
       }
     }
     ```
3. **Microsoft Teams → 发送 Microsoft Graph HTTP 请求**
   - **URI**：`https://graph.microsoft.com/v1.0/me/chats/@{body('分析_JSON')?['chatId']}/messages`
     （即填入分析 JSON 輸出的動態內容 **`chatId`**）
   - **方法**：`POST`
   - **高级参数 → 正文（Body）**：填入分析 JSON 輸出的動態內容 **`graphBody`**
   - **高级参数 → Content-Type**：`application/json`
4. **（選配）OneDrive → 删除文件**：發送成功後刪除觸發檔案（`Id`），保持 `outbox` 資料夾整潔。

### （選配）Flow 2B：建立 Webhook 加速發送流（免 OneDrive 輪詢延遲）

若希望將發送延遲從 1–2 分鐘縮短至 **1–3 秒**，可在保留 Flow 1（OneDrive / `rclone` 收訊息）的同時，改用免費的 **`当收到 Teams Webhook 请求时`** 觸發器建立發送流：

#### 1. 在 Teams 取得免費 Webhook URL（免 IT 審批）

1. 打開 Teams 桌面版或網頁版，在任意群聊或 1:1 聊天右側點 **`...` → 工作流（Workflows）**。
2. 在搜尋框輸入英文 **`webhook`**（勿搜尋中文，避免部分租戶翻譯關鍵字對不上）。
3. 選擇 **`Send webhook alerts from anyone to a conversation`**。
   - **務必選帶 `from anyone` 的模板**：這樣 AnnaHub 可直接透過 `HTTP POST` 觸發，無需額外帳號鑑權。
4. 先隨便選一個聊天對象（下一步會改成動態 `chatId`），點擊 **`Save`** 建立完成。
5. 複製並暫存彈出的 HTTPS URL（含 `sig=...` 密鑰）。

> **安全提示**：URL 中的 `sig=...` 等同於發送密鑰，切勿提交到公開 Git 倉庫或貼到群組。若外洩，在 Power Automate 中關閉或刪除重建該流即可立即失效。

#### 2. 在 Power Automate 改造為 AnnaHub 通用發送流

1. 瀏覽器打開 `make.powerautomate.com`，用公司 Teams 帳號登入。
2. 進入左側 **`我的流（My flows）`** → 找到剛建立的流 → 點擊 **`編輯（Edit）`**。
3. **保留最上方 2 個節點**（`当收到 Teams Webhook 请求时` 與 `Do Not Remove FlowIL`），**刪除其餘預設節點**（從下往上刪：`Condition` → `MessageTitle` → `NormalizedMessage` → `PayloadType`）。
   - **切勿刪除第 1 個觸發器**，否則自建 HTTP 觸發器可能被要求 Power Automate Premium 授權。
4. 在 `Do Not Remove FlowIL` 下方點 **`+` → 添加操作**，搜尋 `Teams`，新增 **`发送 Microsoft Graph HTTP 请求（Send a Microsoft Graph HTTP request）`**：
   - **URI**：
     ```text
     https://graph.microsoft.com/v1.0/me/chats/@{triggerBody()?['chatId']}/messages
     ```
   - **方法（Method）**：`POST`
   - **高级参数 → 正文（Body）**：點右側 **`fx`（插入表達式）**，填入：
     ```text
     triggerBody()?['graphBody']
     ```
   - **高级参数 → Content-Type**：`application/json`
5. 點擊右上角 **`保存（Save）`**。

> **常見錯誤排查**：切勿在此流中使用 **`创建聊天（Create a chat）`** 並讀取 `triggerBody()?['to']`。AnnaHub 外發的 JSON 結構如下（不含 `to` 欄位），誤用會導致 `item/members: null` 並報錯 `'user@odata.bind' field is missing in the request`：
> ```json
> {
>   "chatId": "19:xxx@unq.gbl.spaces",
>   "clientMsgId": "teams:outbox:...",
>   "text": "純文字內容",
>   "graphBody": { "body": { "contentType": "html", "content": "..." } },
>   "createdAt": 1766480400000
> }
> ```

#### 3. 在 AnnaHub `/setup/` 啟用 Webhook 加速

1. 進入 AnnaHub 管理後台 **`/setup/`** → 點擊 **Teams** → **Edit**。
2. 將 **`Send Mode`** 開關切換為 **`Webhook (Fast)`**（關閉則回退至原本的 `outbox/` 模式）。
3. 在 **`Send Webhook URL`** 欄位貼上剛取得的 HTTPS URL（後端會透過 `SecretBox` 加密存入 PostgreSQL）。
4. 點擊 **`Save & Start`** 立即生效。

#### 4. （選配）PowerShell 快速驗證

將 `chatId` 換成自己與某位聯絡人或測試群的真實 ID 後執行（HTTP `202 Accepted` 表示已成功觸發）：

```powershell
$url = "你的_WEBHOOK_HTTPS_URL"
$body = @{
    chatId      = "19:你的測試對話ID@unq.gbl.spaces"
    clientMsgId = "test-001"
    text        = "Webhook 測試成功"
    graphBody   = @{
        body = @{
            contentType = "html"
            content     = "Webhook 測試成功"
        }
    }
} | ConvertTo-Json -Depth 5 -Compress

Invoke-RestMethod -Uri $url -Method Post -ContentType "application/json; charset=utf-8" -Body ([System.Text.Encoding]::UTF8.GetBytes($body))
```

---

## 步驟三（極速直連方案）：使用 `SFTP - SSH` Docker 容器直傳（零 OneDrive 延遲、免 Premium）

Power Automate 的 **`SFTP - SSH`** 屬於免費標準連接器（Standard，單檔上限 50 MB、全程 SSH 加密）。搭配 `docker-compose.yml` 內建的 `sftp` Profile 與 `TeamsHubAdapter` 本地 `FileSystemWatcher` 毫秒級監聽，可徹底省去 OneDrive 雲端推送那 20–30 秒延遲：

1. **在 `.env` 設定 SFTP 密碼**（務必使用強密碼）：
   ```env
   SFTP_BRIDGE_PASS=change-me-strong-sftp-password
   SFTP_BRIDGE_PORT=2222
   # 若部署在公網 VPS，設為 0.0.0.0；若部署在內網 MiniPC 透過反向隧道轉發，保持預設 127.0.0.1 即可
   SFTP_BRIDGE_BIND=127.0.0.1
   ```
2. **啟動 SFTP 容器與 AnnaHub**：
   ```bash
   docker compose --profile sftp up -d --build
   ```
3. **（僅內網 MiniPC 需要）透過公網 VPS 暴露 SFTP 埠**：
   - 在公網 VPS（需於 `/etc/ssh/sshd_config` 開啟 `GatewayPorts clientspecified` 並放行安全群組 TCP `2222`）建立反向隧道：
     ```bash
     ssh -N -o ServerAliveInterval=30 -R 0.0.0.0:2222:127.0.0.1:2222 <你的VPS別名>
     ```
4. **匯入 Power Automate SFTP 模板**：
   - 匯入 [power-automate/teams-fetch-sftp-realtime.zip](power-automate/teams-fetch-sftp-realtime.zip)，建立 `SFTP - SSH` 連線（主機填公網 IP、埠 `2222`、使用者 `annahub`、密碼為 `SFTP_BRIDGE_PASS`、停用主機指紋驗證或填入伺服器 SSH 指紋）。
5. **在 AnnaHub `/setup/` 啟用**：
   - **Teams → Edit** → `Bridge Storage Mode` 選擇 **`SFTP Docker (Fastest / No OneDrive)`**（自動對應 `/bridge/sftp/AnnaTeamsBridge`）→ 搭配 **Webhook (Fast)** 發送模式儲存啟動即可。

---

## 步驟三（推薦替代方案）：使用 `driveone/onedrive` Docker 容器即時同步（免 `rclone`、免自建 App）

若希望脫離 `rclone` 輪詢與 Windows 桌面端中繼，可直接啟用 `docker-compose.yml` 內建的 `onedrive` Profile（基於 [`abraunegg/onedrive`](https://github.com/abraunegg/onedrive) v2.5+，內建官方已註冊應用並支援個人版 OneDrive **WebSocket 即時變更通知**）：

1. **啟動背景服務**（同時帶起 `annahub` 與 `onedrive`，預設僅同步 `AnnaTeamsBridge` 單一資料夾，不會下載整個 OneDrive）：
   ```bash
   docker compose --profile onedrive up -d
   ```
   - 如需調整目標資料夾名稱，可在 `.env` 設定 `ONEDRIVE_BRIDGE_DIR=AnnaTeamsBridge`。
2. **在 AnnaHub `/setup/` 完成網頁授權與啟用**（免進終端機）：
   - 進入 **`/setup/`** → **Teams** → **Edit**
   - **`Bridge Storage Mode`**：選擇 **`OneDrive Docker (Recommended)`**（會自動使用 `/bridge/onedrive/AnnaTeamsBridge`，免手敲路徑）
   - 在展開的 **OneDrive Authorization** 面板中：
     1. 點擊 **`1. Open Microsoft Login`**，在瀏覽器登入個人版 OneDrive 並同意授權；
     2. 將跳轉空白頁的完整網址（或 `?code=...`）貼回輸入框，點擊 **`Submit`**（後端會換取 `refresh_token` 並寫入共享卷 `onedrive_conf`，`onedrive` 容器會自動讀取並開始同步）。
   - 搭配前文 **Flow 2B** 開啟 **`Send Mode: Webhook (Fast)`**，點擊 **`Save & Start`** 即可。

> **備選（終端機互動授權）**：若想手動執行首次授權，也可跑 `docker compose --profile onedrive run --rm -it onedrive`，依提示貼回跳轉網址完成授權後按 `Ctrl + C`，再 `docker compose --profile onedrive up -d`。

---

## 步驟三：在 AnnaHub 宿主機設定 `rclone` 與 `/setup`

1. 安裝官方最新版 `rclone`（勿用 Ubuntu/Debian 內建過舊的 `apt` 版本，否則個人版 OneDrive 下載網域容易超時）：
   ```bash
   curl -fsSL https://rclone.org/install.sh | sudo bash
   rclone config   # 建立名為 onedrive 的個人版 OneDrive remote
   rclone lsf onedrive:AnnaTeamsBridge
   ```
2. 確認 `docker-compose.yml` 已掛載宿主機 `/root/.config/rclone` 至容器。
3. 進入 AnnaHub 管理後台 **`/setup/`** → **Configure QQ / Teams**：
   - 啟用 **Teams** 適配器
   - **`rcloneRemote`**：填入 `onedrive:AnnaTeamsBridge`
   - 填入你的公司帳號 Email（供辨識自身外發訊息）後儲存並重啟適配器。

---

### （選配）Flow 2C：按需下載非圖片附件 Webhook（`file.resolve`）

搭配 `teams-fetch-file-webhook.zip`，只有在使用者點擊非圖片附件卡片（PDF／ZIP／XLSX／DOCX 等）時，才會從 SharePoint 按需抓回檔案：

1. 匯入 [power-automate/teams-fetch-file-webhook.zip](power-automate/teams-fetch-file-webhook.zip)，僅需綁定 **`OneDrive`** 與 **`SharePoint`** 兩個標準連線（若匯入衝突，請改選「新建」而非「更新」舊流）。
2. 儲存後複製該流 **`manual`** 觸發器產生的 HTTPS URL。
3. 進入 AnnaHub **`/setup/`** → **Teams → Edit**，填入 **`File Fetch Webhook URL (optional)`**（後端 AES-GCM 加密儲存）並儲存重啟。
4. 運作流程：客戶端送出 `file.resolve` → AnnaHub 以單飛去重呼叫此 Webhook → 流將二進位內容寫入 `/AnnaTeamsBridge/files/{requestId}.bin`（失敗則寫 `.err` 快速回錯）→ AnnaHub 每 `200ms` 輪詢（上限 45s）、轉存 `/media/`、清理暫存檔，並附帶 `?name=<原檔名>` 下載連結。

---

## 常見注意事項

- **UTF-8 BOM**：Power Automate 的 `json()` 不接受 UTF-8 BOM；`TeamsHubAdapter` 已內建自動剝離輸入 BOM 並以無 BOM UTF-8 寫出 `outbox/*.json`。
- **OneDrive Docker 權限**：`driveone/onedrive` 容器預設以 UID/GID `1000:1000` 執行；若 `annahub`（`root`）先建立了 `/bridge/onedrive` 內子目錄導致同步權限錯誤，請執行 `chown -R 1000:1000 /bridge/onedrive /bridge/onedrive-conf`。
- **非圖片附件大小上限**：`teams-send-webhook.zip` 單檔上限 **15 MB**（Base64 JSON 傳輸）；圖片類 `FileSegment`（如 `+` → 檔案選取 `.png`/`.jpg`）會自動轉為內嵌 `hostedContents` 發送。
- **發送延遲**：OneDrive Outbox 模式受限於免費觸發器輪詢間隔（約 1–2 分鐘）；改用 **Webhook (Fast)** 後可降至 **1–3 秒**。
- **HTTP/2**：`TeamsHubAdapter` 已預設帶上 `--disable-http2` 避免個人版 OneDrive 長連線異常中斷。
- **中國大陸／代理環境**：`rclone` 下載個人版 OneDrive 內容會連線 `my.microsoftpersonalcontent.com`，若使用透明代理請確認該網域未誤走 `DIRECT`。
