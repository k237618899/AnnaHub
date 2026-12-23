# Microsoft Teams Power Automate 橋接設定指南（AnnaHub）

免 IT 管理員 Entra App 審批、免 Power Automate Premium 授權、且**零郵件污染**的企業 M365 Teams 雙向橋接設定。

透過 Power Automate 標準免費連接器（`Microsoft Teams - 发送 Microsoft Graph HTTP 请求` + 個人版 `OneDrive`）作為雲端中繼，再由 AnnaHub 內建的 `TeamsHubAdapter` 透過 `rclone` 讀寫同步，即可在 **Web / UWP / Windows Phone / Android 翻蓋機** 統一收發公司 Teams 訊息。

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
   │  └─ Flow 2 (当创建文件时 /AnnaTeamsBridge/outbox)
   │      ├─ 分析 JSON (json(...) 轉物件)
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

### （選配）同步 Teams 聯絡人頭像（`avatars/`）

`TeamsHubAdapter` 已支援自動讀取 `/AnnaTeamsBridge/avatars/` 內的使用者頭像並存入永久頭像區（`avatar_*`）：
1. 在 Flow 1（或另一條低頻率例如每 6–24 小時的 `计划` 流）對已知聯絡人 AAD `userId` 呼叫：
   - **URI**：`https://graph.microsoft.com/v1.0/users/{userId}/photo/$value`
   - **方法**：`GET`
2. 將回傳內容直接存為 `/AnnaTeamsBridge/avatars/{userId}.jpg`（或 JSON `{ "contentType": "image/jpeg", "contentBytes": "..." }` 存成 `{userId}.json`）。

> 若尚未設定 `avatars/` 同步，Web 版會自動使用依名稱雜湊產生的彩色圓形首字母頭像。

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

## 常見注意事項

- **UTF-8 BOM**：Power Automate 的 `json()` 不接受 UTF-8 BOM；`TeamsHubAdapter` 已內建自動剝離輸入 BOM 並以無 BOM UTF-8 寫出 `outbox/*.json`。
- **發送延遲**：受限於 Power Automate 免費版 OneDrive 觸發器輪詢間隔，從送出訊息到 Teams 端實際出現約需數十秒至 1–2 分鐘。
- **HTTP/2**：`TeamsHubAdapter` 已預設帶上 `--disable-http2` 避免個人版 OneDrive 長連線異常中斷。
- **中國大陸／代理環境**：`rclone` 下載個人版 OneDrive 內容會連線 `my.microsoftpersonalcontent.com`，若使用透明代理請確認該網域未誤走 `DIRECT`。
