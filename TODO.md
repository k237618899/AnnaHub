# AnnaHub TODO & 開發路線圖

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
