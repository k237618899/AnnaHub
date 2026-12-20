# AnnaHub TODO & 開發路線圖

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

---

## 待辦與後續計畫

- [ ] **LINE Sidecar（`adapters/line-adapter`）**：使用 Rust + `line-rs` 接入 `/internal/adapter`，支援 QR / PIN 配對、聯絡人與群組同步。
- [ ] **WhatsApp 進階功能**：
  - [ ] 頭像代理（`/media/avatar/...`）抓取與快取。
  - [ ] 舊歷史訊息的圖片/影片在點開時按需補抓解密（而非僅依賴首次同步）。
  - [ ] 支援更完整的 `ON_DEMAND` 進度回饋與逾時重試。
- [ ] **安全性與維運強化**：
  - [ ] `/setup` 反向代理 HTTPS + Passkey 完整部署範例文件。
  - [ ] `/media/{mediaId}` token 過期或強制驗證選項。
- [ ] **GitHub Actions CI**：自動執行 `dotnet test` 與 `wa-adapter` Go 編譯檢查。
