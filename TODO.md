# AnnaHub TODO & 開發路線圖

## 已完成里程碑 (`v0.5.3` — 2026-12-28)

- [x] **多端未讀計數與已讀狀態即時同步**：
  - [x] `IHubRepository` / `PgHubRepository` 新增 `IncrementChatUnreadAsync`，於非歷史、新插入且非外發的 `message.created` 時原子遞增 `hub_chats.unread_count`。
  - [x] `HubRouterService.HandleChatMarkReadAsync`（及 Telegram `message.read` 且 `still_unread_count == 0`）廣播 `chat.read` 事件（`{ platform, chat_id, unread_count: 0 }`）。
  - [x] Web PWA（`sw.js` `annanext-web-v20`）：處理 `chat.read` / `message.read` 即時清零未讀徽章，並於開啟聊天室時主動呼叫 `chats.mark_read`。
  - [x] `AnnaHub.Tests`：**64/64** 全數通過。

## 已完成里程碑 (`v0.5.2` — 2026-12-25)

- [x] **Teams 雙向非圖片附件與下載檔名還原**：
  - [x] **入站按需下載（Phase 1）**：`TeamsHubAdapter` 解析 `reference` 非圖片附件為可點擊檔案卡片（`teamsref:...`），`file.resolve` 透過單飛去重（`_inFlightFileResolves`）、`CachedFileExists`、`files/{requestId}.bin`/`.err` 200ms 輪詢（45s 逾時）與 `try/finally` 清理回傳下載連結。
  - [x] **出站附件上傳（Phase 2）**：`SendMessageAsync` 支援 `<= 15 MB` 非圖片 `FileSegment` 經 `sendWebhookUrl` 送出 `{ fileName, mimeType, fileBase64, graphBody }`（`SanitizeOutgoingFileName` 淨化檔名並限長 120 字元）；`BuildGraphBodyAsync` 將圖片類 `FileSegment` 轉為內嵌 `hostedContents`。
  - [x] **原檔名還原與去重**：`MediaEndpoints.cs` 支援 `?name=` 查詢參數設定 `Content-Disposition` 原檔名（不再顯示 hash 檔名）；`HubRouterService.BuildEchoMatchKey` 對出站 `file` 回音剝離 `^\d{6}_` 時間前綴去重。
  - [x] **`/setup/` 設定擴充**：新增加密儲存的 `File Fetch Webhook URL (optional)` 欄位（`teamsFetchFileWebhookUrl`）。
- [x] **Teams 圖片相容、Web 載入體驗與 SFTP 選配橋接**：
  - [x] `NormalizeTeamsImageAsync` 透過 `ffmpeg` 將出站 BMP/WebP 轉碼為 PNG 以相容 Graph `hostedContents`；支援 `attachmentContents[]` 與 SharePoint `application/octet-stream` 圖片嗅探。
  - [x] 整合選配 `atmoz/sftp:alpine` Docker profile 與 `teams-fetch-sftp-realtime.zip`、`teams-fetch-inbox-realtime.zip`（含 SharePoint 附件抓圖）。
  - [x] Web PWA（`sw.js` `annanext-web-v19`）：QQ 收藏表情預載、待補圖 Teams 圖片顯示「圖片載入中...」／「圖片暫未載入」卡片、貼上防重複與 Teams 自己頭像回退。
- [x] **Power Automate 模板全數去識別化與命名統一（8 條）**：
  - [x] 清除 `teams-fetch-inbox-realtime.zip` 與 `teams-fetch-sftp-realtime.zip` 內殘留的 `creator.id` / `tenantId` / `lastModifiedBy`，並統一所有 8 條模板的 `displayName` 與 `description`。
  - [x] 修正 `teams-fetch-file-webhook.zip` 孤立 `Microsoft Teams` 連線資源，並將 `teams-send-webhook.zip` 的 `CreateShareLinkV2` 參數改為扁平結構（`id`, `type`, `scope`）。
  - [x] 同步更新 [docs/TEAMS_POWER_AUTOMATE.md](docs/TEAMS_POWER_AUTOMATE.md)。
- [x] **單元測試**：`AnnaHub.Tests` **62/62** 全數通過。

## 已完成里程碑 (`v0.5.1` — 2026-12-24)

- [x] **Teams 系統事件格式化**：跳過無意義 `[Empty]` 系統氣泡，並將 Graph `eventDetail` 轉為可讀標籤（`[會議開始]`、`[會議結束 mm:ss]`、`[開始錄製]`/`[錄製已停止]`、`[成員加入]`/`[成員離開]`、`[群名變更]`、`[已置頂訊息]`）。

## 已完成里程碑 (`v0.5.0` — 2026-12-24)

- [x] **Web Push（VAPID）推播通知與群組靜音**：
  - [x] 整合 `WebPush 1.0.12`、`WebPushService`、`WebPushEndpoints` 與 `hub_push_subscriptions` 資料表，支援自動產生並持久化 VAPID 金鑰（`/app/media-cache/.vapid-keys.json`）。
  - [x] `sw.js`（`annanext-web-v15`）支援背景 `push` 通知與 `notificationclick` 跳轉；`app.js` 自動訂閱並同步 `mute_groups` 偏好（`POST /web/api/push/preferences`，修正 `System.Text.Json` `snake_case` 綁定問題）與靜音圖示 `🔇`。
- [x] **Microsoft Teams 完整強化與模板打包**：
  - [x] 支援 Power Automate **Webhook 加速發送**（`Send Mode: Webhook (Fast)`，延遲降至 1–3 秒）。
  - [x] 支援 **`abraunegg/onedrive` Docker Profile** 與 `/setup/` 網頁內一鍵 OAuth 授權。
  - [x] 支援輕量 **8 秒 `inbox/` 快速收訊輪詢**、Adaptive/Hero Card 文字提取（修復 Jira `[Empty]`）、`from.application` bot 發言者名稱、`hostedContents` 內嵌圖片（同時解析 `contentBytes`/`$content` 並透過 `seenKey + ":img"` 回補）、`ExtractPeerAadId` 修復 1:1 錯誤本人頭像、`avatars/` 永久頭像同步與 `replaced_message_id` 去重防重複氣泡。
  - [x] 新增 5 條已去識別化、可直接匯入的 Power Automate 模板至 [docs/power-automate/](docs/power-automate/)（並將 `Teams自動抓取` 兩層 `Foreach` 設為並行度 `1` 防變數競爭）。
- [x] **Web PWA 體驗與反代相容性**：
  - [x] `AdminAuthService.CreateFido2()` 自動依 `Origin`／`X-Forwarded-*` 標頭推導 WebAuthn `rpId` 與 `Origins`，修復反向代理下無法註冊 Passkey 的問題。
  - [x] `/web/` 支援樂觀發送、`Ctrl+V` 貼圖上傳、收藏表情「載入更多」保留捲動位置、確定性彩色首字母頭像，以及舊 1:1 訊息頭像回退至聊天對象頭像。

## 已完成里程碑 (`v0.4.0` — 2026-12-23)

- [x] **內建響應式 `/web/` PWA 客戶端**：
  - [x] 支援桌面雙欄與行動端單欄響應式佈局、Service Worker 離線殼層、統一 `icon.png` 與 iOS standalone 安全區域修正（`apple-mobile-web-app-status-bar-style: default`、`position: fixed; inset: 0`）。
  - [x] 支援 **AnnaHub 多平台聚合**與 **OneBot 11 直連 WebSocket** 雙協定切換（`onebot-client.js`，含 Mixed Content 防護與 `base64://` 上傳）。
  - [x] 頂欄本人頭像、外發訊息頭像、收藏表情分頁「載入更多」（上限 300）、Telegram `face` 文字回退、`<meta name="referrer" content="no-referrer">`。
  - [x] **區隔清楚的平台徽章配色**（`QQ` `#0EA5E9`、`TG` `#1D4ED8`、`WA` `#16A34A`、`TMS` `#6D28D9`、`LINE` `#65A30D`）、自動換行不裁切的篩選按鈕、可自由拖曳調整寬度的左側列表欄（`240px–560px`、`localStorage` 記憶、雙擊重設 `340px`）。
  - [x] **局部增量更新與防閃爍**：`Chats` 與 `Groups` 改為 keyed DOM 更新（重用 `<img>` 頭像不閃爍）、`Friends` 支援依 `category_order` 排序且預設收合的可摺疊分組；聊天室改為增量附加訊息與貼底自動捲動（圖片載入完成後仍保持貼底）。
  - [x] 修正部分 `chat.updated` 事件覆蓋 `unread_count`、`is_pinned`、`is_muted` 的問題。
- [x] **Cloudflare / 反代頭像穩定度與目錄回填**：
  - [x] `MediaEndpoints.cs` 為 `/media/avatar_*` 加上 `Cache-Control: private, max-age=604800, immutable`（其他 `/media/*` 為 `private, max-age=86400`），避免瀏覽器重載時重複打回來源站。
  - [x] `/web/` 端 `/media/` 頭像加入最多 **4** 條併發佇列、失敗自動重試一次（`800ms`）與 60 秒冷卻。
  - [x] `PgHubRepository.ListContactsAsync` / `ListGroupsAsync` 補上 `COALESCE(..., hub_chats.avatar_url)`，一次回填 Web／UWP／Android 三端的 Telegram 群組與好友頭像。
  - [x] 修復 SPA Fallback 路由（`:nonfile` 約束），確保靜態資源正確回傳 `Content-Type`。
- [x] **文件**：新增 [Microsoft Teams Power Automate 橋接設定指南](docs/TEAMS_POWER_AUTOMATE.md)。

## 已完成里程碑 (`v0.3.0` — 2026-12-22)

- [x] **Telegram 穩定度與頭像完整性**：
  - [x] 修復 Docker 重啟後每次需重掃 QR 的問題：當 `client.UserId != 0` 時直接透過 `Users_GetUsers(InputUser.Self)` 續期既有 session，不再誤觸發 `phone_number` 驗證錯誤。
  - [x] 修復通知顯示 `telegram:channel:...` ID 的問題：`ResolveSenderName` 補齊群組／頻道標題查詢。
  - [x] 新增聊天室背景頭像同步（`SyncAvatarsInBackgroundAsync`）與聊天室內發言者頭像同步（`QueueSenderAvatarIfMissing`），並保留 `hub_chats` 既有 `IsPinned` / `IsMuted` / 頭像與較新訊息預覽。
  - [x] 歷史訊息（`FetchHistoryAsync`）改為懶載入媒體（`emitMediaDownload: false`），消除切換群組/頻道長時間卡頓。
  - [x] 實作 `FetchMessageAsync(chatId, messageId)`：即使容器重啟或快取淘汰，重試舊訊息仍可回 Telegram 源站重抓並補齊 `_mediaRefs`。
- [x] **全平台統一三層多媒體策略（`MediaProxyService`）**：
  - [x] **永久頭像區**：`persistent: true` 使用 `avatar_` 前綴儲存，於 `MaybeCleanupCache` 豁免 72h TTL 與 LRU 淘汰。
  - [x] **影片按需下載與 540p 轉碼**：Telegram 不再自動下載入站影片，首次播放才下載並統一轉為 **540p**（`min(960,iw):min(540,ih)`、`maxrate 900k`、`AAC 64k`、`+faststart`）；同步套用至所有平台的 `transcode=mp4` / `ProxyExternalMediaAsync`。
  - [x] **圖片 1024px 壓縮**：`SaveUploadAsync` 新增 `compressImage1024`（`>40 KB` 且壓縮後較小才取代），`ProxyExternalMediaAsync` 預設長邊 `1024px`。
  - [x] 預設快取上限自 `512 MB` 調升至 **`1536 MB`**；新增 `CachedFileExists` 確保不會回傳已淘汰的 404 快取連結；非永久上傳完成後亦主動觸發快取清理。
- [x] **單元測試**：`AnnaHub.Tests` **54/54** 全數通過。

## 已完成里程碑 (`v0.2.0` — 2026-12-21)

- [x] **客戶端媒體上傳與跨平台修復**：
  - [x] 新增 `POST /media/client-upload`（`ANNAHUB_CLIENT_TOKEN` fail-closed，預設上限 25 MB）與 `IHubMediaStore` 內部快取讀取介面。
  - [x] 統一 `LocalOutgoingMediaResolver`（OneBot11 / Teams / Telegram 共用），強制驗證 HMAC `token=`、拒絕 `media:` / `proxy_*` 外洩與未驗證外部 URL，並加上讀取容量上限。
  - [x] 修復 `OneBot11HubAdapter` `data: null` 導致的 `JValue` 崩潰；修復 **Linux Docker 上 `Uri.TryCreate("/media/...", UriKind.Absolute)` 誤判為 `file://`** 導致圖片／語音發送失敗的問題。
  - [x] 修復 Android `MediaRecorder` 產生的通用 `ftyp`（`isom`/`mp42`/`mp41`）在宣告 `audio/mp4`/`.m4a` 時被誤判成 `.mp4` 的問題。
  - [x] 修復 PostgreSQL `22021` UTF-8 `0x00` 錯誤：`PgHubRepository.StripJsonNul` 採反斜線奇偶掃描（保留字面文字 `\u0000` 不破 JSON），並於 `BuildChatKey` / `BuildMessageKey` / 聯絡人 / 群組統一套用 `StripNul`。
- [x] **內建 Telegram Adapter（`WTelegramClient` 4.4.13 + `QRCoder` 1.10.0）**：
  - [x] `/setup` 支援 **QR 掃碼登入 + 2FA 密碼互動驗證**（`POST /setup/api/adapters/{platform}/auth-input`，無等待提示時回 `409 Conflict`，不殘留明文密碼），並支援可選手機驗證碼模式。
  - [x] 支援 `-100...` 頻道/超級群組 ID 正規化、即時新訊／編輯（`message.updated`）／已讀回執、媒體自動快取與 `tg_data:/data/telegram` 持久化。
  - [x] 啟停鎖定防競態、主動遮罩日誌中的 `apiHash`/電話/2FA 密碼，以及 Linux `0700`/`0600` session 權限限制。
- [x] **安全性與路由強化**：
  - [x] `/internal/adapter` 改為 fail-closed（`503`）且採常數時間比對；`GET /media/{mediaId}` 支援 `X-Adapter-Token`（仍強制驗證 HMAC `token=`）；`wa-adapter` 外發抓本機 `/media/` 補上 `X-Adapter-Token` 並加 `CheckRedirect` 跨源剝離。
  - [x] `/setup/index.html` 移除 `innerHTML` / inline 事件與 `data:image/svg+xml` XSS 風險，`AdminEndpoints` 加入 `{platform}` 名稱白名單（`400`）。
  - [x] `HubRouterService`：`ResolvePlatform` 改動態查 `_adapters.ContainsKey`、文字回音去重視窗收緊為 `30s` 且跳過空文字、補充例外日誌與斷線 `platform.status` 廣播。
- [x] **LINE 可行性 Spike（低優先級存檔）**：完成評估（`evex-dev/linejs` / `softnetics/line-rs` 活躍但具封號風險；Chrome Extension 預計 2027-01-26 停用影響 `beeper/line`；WeChat 暫不實作）。
- [x] **單元測試**：`AnnaHub.Tests` **54/54** 全數通過。

## 已完成里程碑 (`v0.1.0`)

- [x] **核心架構與資料庫**：完成 `AnnaHub.Contracts`、`AnnaHub.Core`、`AnnaHub.Server`，整合 **PostgreSQL 19**（`JSONB` segments、`pg_trgm` 搜尋、加密 Adapter 設定、`pgdata` 持久化）。
- [x] **Web 管理後台（`/setup`）**：內網預設限制（`ADMIN_ALLOW_LAN_ONLY`）、管理員密碼登入、WebAuthn Passkey 基礎支援、各平台表單與編輯回填、QR 圖片即時渲染與自動輪詢、狀態徽章防溢位。
- [x] **QQ（OneBot 11）Adapter**：自動同步好友分組、群組與歷史紀錄；支援 `seq:`/`id:` 自適應游標、引用回覆、收藏表情、轉發展開與 `get_msg` / `media.resolve` / `file.resolve`。
- [x] **Microsoft Teams Adapter**：遷移自 `teams_bridge.py`，支援 `rclone --disable-http2`（含並行讀取與逾時殺進程樹）、UTF-8 BOM 自動處理、140+ QQ 表情轉 Emoji、圖片 Base64 內嵌、去重與精準通知（只對 `outcome.Inserted` 廣播）。
- [x] **WhatsApp Sidecar（`adapters/wa-adapter`，Go + `whatsmeow`）**：
  - [x] `/internal/adapter` WebSocket 註冊、狀態與 QR 推送、一鍵 `Reconnect` 重產 QR。
  - [x] E2EE 媒體解密並轉存 Hub `/media/upload`（搭配持久化 `media_cache` volume）。
  - [x] 聯絡人（排除 `@lid` 重複別名）、群組（`@g.us`）、歷史（`HistorySync` 靜音入庫）與 `@提及` 解析。
  - [x] 透過 `BuildHistorySyncRequest` 支援 `ON_DEMAND` 按需補拉舊訊息。
- [x] **媒體代理與 GPU 轉碼**：支援 `h264_nvenc`（Quadro P400 / CUDA）自動偵測與 `libx264` CPU 自動回退、per-hash 鎖與原子寫入、QQ `rkey` 過期自動刷新、本機 `/media/` 防套娃代理，以及 TTL / LRU 快取自動清理。
- [x] **單元測試**：修復 `AdminSecurityTests` 與 `TeamsAndMediaTests`，`AnnaHub.Tests` **18/18** 全數通過。
- [x] **媒體存取安全（2026-12-21）**：
  - [x] `/ws`、`/media/*` 與 `/media/upload` 依用途分離客戶端／Sidecar 權杖；未配置時 fail-closed（端點回 503，不允許空權杖冒充認證）。
  - [x] 媒體下載使用 HMAC 簽名 URL；簽章金鑰可明示設定，未設定時以持久化 volume 的隨機金鑰為預設。
  - [x] 客戶端只對同源 Hub 媒體附加 `access_token`，不洩漏給第三方媒體來源；Sidecar 上傳／內部連線帶 `X-Adapter-Token`。
- [x] **WhatsApp 歷史與頭像（2026-12-21）**：
  - [x] 聯絡人與群組頭像同步、代理與持久化快取。
  - [x] 初次歷史同步以外的舊圖片／影片，在開啟時透過 sidecar 按需補抓、解密、上傳並快取（記憶體 LRU，重啟後可重新取得）。
  - [x] 歷史補拉回傳 `complete`／`retryable`／`error` 狀態，客戶端可區分重試與永久錯誤，不再把逾時或未完成當成空歷史。
  - [x] 補上 `media.resolve`／`file.resolve` 支援與對應測試；wa-adapter 的 Docker build context 補齊所有 Go 原始檔與 `go.sum`。

---

## 待辦與後續計畫

- [ ] **Web 雙軌託管與直連 `wss://` 支援（進行中）**：
  - [ ] **公網 VPS 直接部署 & 內網 STUN `wss://` 範例**：提供標準 VPS（80/443 自動 TLS，Docker Compose 一鍵開站）與家庭內網 / IPv6 + STUN 直連（Cloudflare DNS-01 灰雲朵，零 CDN 減速）兩種部署範例，支援 `wss://` 與 `https://.../media`，並提供 iOS 9 相容（ZeroSSL / 根憑證描述檔）說明。
  - [ ] **HTTP 長輪詢 Fallback API**（如 `GET /lite/api/poll`、`POST /lite/api/send`）：相容不支援 RFC 6455 `WebSocket` 與 TLS 1.2 的古董瀏覽器（如 **Android 2.3.4 Xperia Play 原廠瀏覽器**、iOS 5/6 等）。
  - [x] **託管 `/web/` 現代 PWA 前端**：已完成響應式雙欄／行動版 UI、AnnaHub 與 OneBot 11 雙協定直連、限流重試與 iOS PWA 適配。
  - [ ] **託管 `/lite/` 極輕量 ES5 前端**：共用同一套 `/ws` 與 `/media` API，並於 `/web/` 偵測舊瀏覽器時自動導向 `/lite/`。
  - [ ] **Web Push（VAPID）推播支援**：提供 iOS 16.4+ PWA 加入主畫面後的鎖屏推播能力（免 $99 Apple Developer 憑證與 7 天重簽）。
- [ ] **LINE Sidecar（`adapters/line-adapter`，低優先級）**：視未來副號測試需求評估 `softnetics/line-rs` 或 `evex-dev/linejs` 接入 `/internal/adapter`（WeChat 暫不實作）。
- [ ] **Telegram 進階整理與體驗**：
  - [ ] 將 `TelegramHubAdapter.cs` 拆分為設定／認證／訊息映射／ID 解析模組。
  - [ ] 補齊外發語音 `DocumentAttributeAudio` voice 旗標與更完整的貼圖轉碼。
- [ ] **管理後台機密遮罩**：`GET /setup/api/adapters/{platform}` 對 `apiHash` / `accessToken` 改採遮罩回傳（留空保留原值）。
- [ ] **WhatsApp 進階功能**：
  - [ ] 開機後首次點開舊歷史媒體仍需等待記憶體 LRU 重新同步；可評估跨重啟的持久化索引或預取策略。
  - [ ] 將 `ON_DEMAND` 的進度百分比與更細緻的 ETA 回饋延伸到管理後台。
  - [ ] 補強弱網的手機實測矩陣（Wi-Fi 休眠、STUN 換埠、長時背景連線）。
- [ ] **安全性與維運強化**：
  - [ ] `/setup` 反向代理 HTTPS + Passkey 完整部署範例文件。
  - [ ] 短時效／可撤銷的簽章 URL 選項（目前為長期金鑰 HMAC + 客戶端權杖雙層保護）。
- [ ] **GitHub Actions CI**：自動執行 `dotnet test` 與 `wa-adapter` Go 編譯檢查。
