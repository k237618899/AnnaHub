# AnnaHub

**AnnaHub** 是為 [AnnaMessagerNext](https://github.com/k237618899/AnnaMessager) 打造的獨立多 IM 聚合後端閘道（C# / .NET 10 + PostgreSQL 19 + FFmpeg NVENC + Sidecars）。

透過 **單一 WebSocket（`/ws`）** 與 **HTTP 媒體代理（`/media`）**，讓 Windows 10 Mobile（Lumia 950 XL）、Android 傳統翻蓋機（Sharp SH-02L）與桌面端只需維持一條連線，即可統一收發 **QQ（OneBot 11）**、**Microsoft Teams**、**WhatsApp（`whatsmeow`）** 與 **Telegram（`WTelegramClient`）** 的訊息、目錄與歷史紀錄。

---

## 目前已支援平台

| 平台 | 整合方式 | 狀態 | 特色 |
|---|---|---|---|
| **QQ** | 內建 `OneBot11HubAdapter` | ✅ 已可用 | 相容 LLOneBot / LuckyLilliaBot / NapCat；支援 `seq:`/`id:` 歷史游標、好友分組、收藏表情、引用回覆、轉發解析、`rkey` 過期自動刷新、`base64://` 本機媒體外發 |
| **Microsoft Teams** | 內建 `TeamsHubAdapter` | ✅ 已可用 | 透過 Power Automate + OneDrive（`abraunegg/onedrive` Docker 容器、`rclone`，或選配 `SFTP` profile）橋接，附 **8** 條可匯入去識別化模板（詳見 [設定指南](docs/TEAMS_POWER_AUTOMATE.md)）；支援 Webhook 1–3 秒加速發送、即時 `inbox/` 收訊、`hostedContents` 與 SharePoint `attachmentContents` 圖片、**雙向非圖片附檔**（入站 `file.resolve` 按需下載並還原 `?name=` 原檔名、出站 `<= 15 MB` 經 `OneDrive for Business` 上傳）、出站 BMP/WebP 自動轉 PNG、`Office 365 Users` 頭像同步、Adaptive/Hero Card 文字提取、140+ QQ 表情轉 Emoji 與檔案／圖片去重防誤報 |
| **WhatsApp** | Go Sidecar `adapters/wa-adapter`（`whatsmeow`） | ✅ 已可用 | `/setup` 網頁即時 QR 掃碼與一鍵 Reconnect 重產、E2EE 媒體解密轉存 Hub、聯絡人去重（過濾 `@lid` 別名）、群組 `@g.us` 識別、`@提及` 解析、`ON_DEMAND` 按需補拉舊訊息、聯絡人/群組頭像同步、舊歷史媒體按需解密（32 MiB 記憶體 LRU，重啟後需重新同步）、`media.resolve`/`file.resolve` 媒體解析、外發與上傳端點 `X-Adapter-Token` 驗證（跨源重定向剝離） |
| **Telegram** | 內建 `TelegramHubAdapter`（`WTelegramClient` + `QRCoder`） | ✅ 已可用 | `/setup` 網頁即時 **QR 掃碼登入 + 2FA 密碼互動驗證**（可選手機驗證碼模式）、**重啟免重掃自動續期**（`Users_GetUsers(InputUser.Self)`）、聊天室與發言者背景頭像同步（永久區免淘汰）、`-100...` 頻道/超級群組 ID 正規化、即時新訊／編輯／已讀回執、`FetchMessageAsync` 舊圖回源重抓、**影片按需下載並轉碼 540p**、圖片壓縮 `1024px`、Unix `0700`/`0600` session 權限與日誌機敏值遮罩 |
| **Web PWA（`/web/`）** | 內建靜態託管 | ✅ 已可用 | 響應式雙欄／行動版 UI、支援 **AnnaHub 多平台聚合**與 **OneBot 11 直連 WS**、**VAPID Web Push 推播（含群組靜音同步）**、樂觀發送、`Ctrl+V` 貼圖上傳、keyed DOM 局部更新、可拖曳列表欄寬、可摺疊好友分組、區隔平台徽章顏色、4 條併發限流與自動重試、iOS standalone PWA 適配 |
| **LINE** | Sidecar（低優先級評估） | 🧪 已完成 Spike | 評估結論：`evex-dev/linejs` / `softnetics/line-rs` 活躍但非官方方案有封號風險；Chrome Extension 預計 2027-01-26 停用（影響 `beeper/line`）；WeChat 暫不實作 |

---

## 核心功能

- **統一 WebSocket 協議（`/ws`）**：單連線 RPC + 推播事件（`message.created`、`chat.updated`、`platform.status`），內建 `outcome.Inserted` 去重與 `message.synced` 靜音歷史同步，避免重啟或歷史回填時狂發通知。
- **PostgreSQL 19 持久化存儲**：`hub_chats`、`hub_messages`（`JSONB` segments + `pg_trgm` 搜尋）、`hub_contacts`、`hub_groups`、`hub_adapters`（AES-GCM 加密設定）。
- **媒體快取與 GPU 硬體轉碼代理（`/media`）**：
  - `POST /media/client-upload`（`ANNAHUB_CLIENT_TOKEN` fail-closed、預設上限 25 MB）、`/media/upload`（`ANNAHUB_ADAPTER_TOKEN`）與 `/media/{mediaId}` 使用持久化 Docker Volume（`media_cache:/app/media-cache`），重啟／重建容器不遺失檔案。
  - 內建 `LocalOutgoingMediaResolver` 統一處理外發媒體（強制驗證 HMAC `token=`、拒絕 `proxy_*` 外洩、Linux `file://` 相對路徑修正，並支援 Android M4A `ftyp` `isom`/`mp42` 辨識為 `.m4a`）。
  - `/media/proxy/{kind}`（`image` / `audio` / `video`）支援 **NVIDIA Quadro / CUDA + `h264_nvenc`** 自動偵測與 `libx264` CPU 自動回退，輸出 WP10M／翻蓋機友善的 **540p** H.264 `Constrained Baseline`（`maxrate 900k`、`AAC 64k`、`yuv420p`、`+faststart`）MP4；圖片預設壓縮至長邊 **`1024px`**。
  - 內建 per-hash 鎖與 `.tmp` 原子寫入，上游 `400/403/404/410`（如 QQ `rkey` 過期）時支援依 `chat_id`/`msg_id`/`file_id` 自動刷新重試；`CachedFileExists` 防止回傳已淘汰的死連結。
  - 內建 TTL（預設 72 小時）與容量上限 LRU 清理（預設 **1536 MB**），自動跳過 dotfiles 與永久頭像（`avatar_*` 前綴豁免 TTL／LRU 淘汰，保護聊天室與發言者頭像）。
- **Web 管理後台（`/setup`）**：
  - 預設限制內網存取（`ADMIN_ALLOW_LAN_ONLY=true`），支援管理員密碼登入與 **WebAuthn Passkey**（自動依 `Origin` / `X-Forwarded-Proto` / `X-Forwarded-Host` 推導 `rpId` 與 `Origins`，相容 Lucky 等反向代理）。
  - 支援 **OneDrive Docker (`abraunegg/onedrive`)** 網頁內 OAuth 授權流程與 Teams Webhook 加速模式切換。
  - 動態管理 QQ / Teams / WhatsApp / Telegram 帳號、即時狀態徽章、PNG/JPEG/GIF/WebP QR 掃碼、Telegram 2FA 互動輸入與自動輪詢（嚴格 DOM 建立與 `platform` 名稱白名單防 XSS）。

---

## 快速部署（Docker Compose）

### 1. 取得程式碼

```bash
git clone https://github.com/k237618899/AnnaHub.git
cd AnnaHub
```

### 2. 建立本地設定 `docker-compose.override.yml`（已加入 `.gitignore`）

將密碼、金鑰與（選用）NVIDIA GPU 掛載放在 `docker-compose.override.yml`，避免日後 `git pull` / `git reset --hard` 覆蓋：

```yaml
services:
  annahub:
    runtime: nvidia # 若無 NVIDIA GPU 請移除此行與 deploy 區塊
    environment:
      ADMIN_PASSWORD: "change-me-admin-password"
      ANNAHUB_SESSION_SECRET: "change-me-session-secret"
      ANNAHUB_SECRET_KEY: "change-me-encryption-key"
      NVIDIA_VISIBLE_DEVICES: "all"
      NVIDIA_DRIVER_CAPABILITIES: "compute,video,utility"
      ANNAHUB_HWACCEL: "auto"            # auto | nvenc | cpu
      ANNAHUB_MEDIA_CACHE_MAX_MB: "1536"
      ANNAHUB_MEDIA_CACHE_TTL_HOURS: "72"
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              count: all
              capabilities: [gpu, video]
```

> 若要啟用 Microsoft Teams `rclone` 模式，請先在宿主機完成 `rclone config`，`docker-compose.yml` 已將 `/root/.config/rclone` 掛載進容器。

媒體端點與 WhatsApp 上傳採預設拒絕（fail-closed），請在 `AnnaHub/.env`（已列入 `.gitignore`）設定共用權杖；Compose 會把 `ANNAHUB_CLIENT_TOKEN` 與 `ANNAHUB_MEDIA_SECRET` 注入 AnnaHub，並把 `ANNAHUB_ADAPTER_TOKEN` 同時注入 AnnaHub 與 `wa-adapter`：

```dotenv
ANNAHUB_CLIENT_TOKEN=change-me-client-token
ANNAHUB_ADAPTER_TOKEN=change-me-adapter-token
ANNAHUB_MEDIA_SECRET=change-me-media-signing-secret
```

`ANNAHUB_CLIENT_TOKEN` 是 Desktop／Android／WP 客戶端連線 `/ws` 與存取 `/media` 的共用權杖；`ANNAHUB_ADAPTER_TOKEN` 是 Sidecar 上傳與內部連線的權杖。`ANNAHUB_MEDIA_SECRET` 未設定時，AnnaHub 會在 `media-cache` Volume 首次啟動時自動產生並持久化一把隨機簽章金鑰（多實例部署請明示設定同一把）。

### 3. 啟動服務

```bash
# 僅啟動 PostgreSQL + AnnaHub (QQ / Teams)
docker compose up -d --build

# 一併啟動 WhatsApp Sidecar (whatsmeow)
docker compose --profile whatsapp up -d --build
```

### 4. 後台設定與配對

1. 瀏覽器開啟 `http://<SERVER_IP>:5100/setup/` 並使用 `ADMIN_PASSWORD` 登入。
2. 在 **Configure QQ / Teams** 區塊填入連線設定並啟用。
3. 若啟用 WhatsApp，在 **Configured Adapters** 的 **WhatsApp** 卡片點 **QR**（若已逾時則點 **Reconnect**，系統會自動產生全新 QR 並輪詢），用手機 WhatsApp 掃碼即可完成配對。

---

## 常用環境變數

| 變數名稱 | 預設值 | 說明 |
|---|---|---|
| `ADMIN_PASSWORD` | _(空)_ | `/setup` 後台初始化管理員密碼 |
| `ANNAHUB_SESSION_SECRET` | _(自動產生)_ | 後台登入 Cookie 簽章金鑰 |
| `ANNAHUB_SECRET_KEY` | `annahub-dev-secret-key-change-me` | 加密資料庫內 Adapter 設定的金鑰（務必固定） |
| `ANNAHUB_CLIENT_TOKEN` | _(空)_ | 客戶端存取 `/ws` 與 `/media` 的共用權杖；未設定時媒體端點回 `503`，`/ws` 仍在未配置時相容放行，配置後要求 `Authorization: Bearer` 或 `access_token` 查詢參數 |
| `ANNAHUB_ADAPTER_TOKEN` | _(空)_ | `/internal/adapter` 與 `/media/upload` 的 Sidecar 共用權杖；未設定時回 `503`，WhatsApp 上傳必須設定 |
| `ANNAHUB_MEDIA_SECRET` | _(自動產生並持久化)_ | `/media/{id}?token=...` 簽章金鑰；未設定時在 `media-cache/.media-signing-key` 產生隨機金鑰 |
| `ANNAHUB_HWACCEL` | `auto` | 影片轉碼硬體加速模式：`auto`、`nvenc`、`cpu` |
| `ANNAHUB_MEDIA_CACHE_MAX_MB` | `1536` | `/app/media-cache` LRU 容量上限（MB） |
| `ANNAHUB_MEDIA_CACHE_TTL_HOURS` | `72` | 媒體快取檔案保留時間（小時） |
| `ANNAHUB_MEDIA_MAX_UPLOAD_MB` | `100` | `/media/upload`（Sidecar）單檔大小上限（MB） |
| `ANNAHUB_MEDIA_MAX_CLIENT_UPLOAD_MB` | `25` | `/media/client-upload`（客戶端）單檔大小上限（MB） |
| `TELEGRAM_SESSION_PATH` | `/data/telegram/telegram.session` | Telegram MTProto session 檔路徑（建議掛載持久化 Volume `tg_data:/data/telegram`） |

---

## 專案結構

```text
AnnaHub/
├── src/
│   ├── AnnaHub.Contracts/      # netstandard1.4 共享 DTO（與 AnnaMessagerNext 同步）
│   ├── AnnaHub.Core/           # Hub 路由、PostgreSQL 儲存、媒體代理、QQ / Teams / Telegram Adapter
│   └── AnnaHub.Server/         # ASP.NET Core 服務、WS / HTTP 端點、/setup 後台 UI
├── adapters/
│   └── wa-adapter/             # Go + whatsmeow WhatsApp Sidecar
├── tests/
│   └── AnnaHub.Tests/          # xUnit 單元測試（目前 64 項全數通過，涵蓋媒體安全、路由去重、已讀同步、Teams 附件、Telegram 與合約序列化）
└── docker-compose.yml          # PostgreSQL 19 + AnnaHub + WhatsApp profile
```

## 未來展望與跨平台路線圖

為了在**不經過 CDN / Tunnel 中轉減速**的前提下，同時支援現代與經典低規格裝置，後續規劃採以下分期路線（詳見 [TODO.md](TODO.md)）：

- **彈性部署與 `wss://` 支援**：既支援**直接部署於一般公網 VPS**（Docker Compose 一鍵上線，搭配標準 80/443 自動簽發 TLS 憑證），也支援**家庭內網 / IPv6 實體機 + STUN 直連**（Caddy + Cloudflare DNS-01 灰雲朵直連，零 CDN 減速），一次解決 Mixed Content、CORS、PWA 與麥克風權限限制；iOS 9 等舊系統可搭配 ZeroSSL 或單次信任描述檔。
- **Web 雙軌前端託管**：
  - **`/web/`（現代 PWA 版，已上線）**：面向 iOS 16.4+（後續再補 Web Push 鎖屏推播）、現代 Android 與桌面瀏覽器，支援 AnnaHub 與 OneBot 11 雙協定切換、`MediaRecorder` 語音錄製與響應式雙欄 UI。
  - **`/lite/`（極輕量 ES5 版 + HTTP 輪詢 Fallback）**：零框架（約 20–40 KB），專為 **iPhone 4s / iPod touch 5（iOS 9.3.5/9.3.6）**、**Sony Ericsson Xperia Play（Android 2.3.4 / 4.x）** 等 512 MB RAM 經典裝置設計，直接複用伺服器端 540p H.264 Baseline MP4 與 1024px JPEG。
- **LINE Sidecar（低優先級）**：未來視需要評估接入 `adapters/line-adapter`。

## 測試

```bash
dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release
```

## 授權條款

本專案採用 [GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE) 授權。
