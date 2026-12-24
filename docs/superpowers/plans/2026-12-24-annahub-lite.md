# AnnaHub Lite Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 讓 Kobo Sage 和 Kindle Paperwhite 3 用內建瀏覽器，在 `/lite/` 完成不依賴 JavaScript 的純文字聊天。

**Architecture:** AnnaHub 以同源 HTML 頁面和 POST 表單提供介面；查詢與發送經固定的 `HubRequest` 呼叫沿用 Hub 邏輯。短效會話、CSRF 檢查與一次性提交識別只服務 `/lite/`，不改 `/ws` 或 `/web/`。

**Tech Stack:** ASP.NET Core／.NET 10、既有 Newtonsoft.Json／PostgreSQL、HTML／CSS、xUnit。測試用 `Microsoft.AspNetCore.TestHost` 10.0.0，不加正式環境套件。

**Spec:** [AnnaHub Lite 首版設計](../specs/2026-12-24-annahub-lite-design.md)

## Global Constraints

- UTF-8、單欄、普通連結和表單、少量 CSS；每頁最多 25 筆會話或 25 則訊息。無 JavaScript、XHR、WebSocket、外部資源、背景刷新或媒體載入。
- 正式環境只走 HTTPS；不降低既有 TLS 設定。不加入 OneBot 直連、自動導向、推播、不改原生程式。
- `/lite/` 不開放通用 RPC，不走管理員身分，權杖不得進網址、回應、Cookie 或日誌；會話及表單資料不回傳至第三方。
- 首輪必測 Kobo Sage 與 Kindle Paperwhite 3 的內建瀏覽器；Xperia Play、iOS 9 待實機驗證。Oasis 2、PSP、PS Vita、3DS 選測。
- 所有命令從 AnnaHub 根目錄執行。功能提交只納入該步涉及的檔案；不得把真實帳號、對話或部署憑證寫入 Git。

## Review Focus

- 未登入、權杖未配置，以及 HTTP 偽裝成 HTTPS：拒絕而不是放行（任務 1）。
- 過期 Cookie 被重播，或登出後再次使用：舊會話無效（任務 1）。
- Teams 等平台 ID 含 `@`、`:`、`&`，文字含 HTML：ID 不變形，正文只作文字顯示（任務 2）。
- 歷史結果 `complete=false` 但仍有快取：保留快取且標示暫不可用（任務 2）。
- 同一提交同時到達，或上游已收件但 Hub 未取得確認：最多呼叫一次，不聲稱未送達（任務 3）。

## 檔案分工

| 路徑 | 職責 |
| --- | --- |
| `src/AnnaHub.Server/Endpoints/LiteEndpoints.cs`、`src/AnnaHub.Server/Program.cs` | `/lite/` 路由、登入與登出、表單與查詢處理、服務註冊 |
| `src/AnnaHub.Server/Lite/LiteSessionStore.cs` | 單實例短效會話與一次性提交識別 |
| `src/AnnaHub.Server/Lite/LitePages.cs`、`src/AnnaHub.Server/Lite/LiteHub.cs` | HTML 輸出、固定 Hub 操作與資料轉換 |
| `src/AnnaHub.Core/Storage/PgHubRepository.cs` | 用索引確認會話存在，不擴大共享介面或改 DB 結構 |
| `tests/AnnaHub.Tests/LiteTestHost.cs`、`LiteAuthTests.cs`、`LiteReadTests.cs`、`LiteSendTests.cs`（同測試目錄） | TestServer、固定的假 Hub 與 HTTP 行為測試；測試套件寫入 `tests/AnnaHub.Tests/AnnaHub.Tests.csproj` |
| `docs/LITE_VALIDATION.md` | 無個資的連線、部署及實機驗收紀錄 |

---

### 任務 0：先確認兩台能連同一個 HTTPS 測試入口

**檔案：** `docs/LITE_VALIDATION.md`。

- [ ] 開始前跑 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release`，記下實際結果；與 Lite 無關的失敗另記，不改舊測試來掩蓋。用測試站的既有 `/health` 作為無憑證輸入、無聊天資料的探測頁。
- [ ] 請裝置持有人用兩台內建瀏覽器各開同一 URL。記錄型號、韌體、日期、入口類型和結果，不記可辨識的私人網址或權杖；成功須實際看到 `status: ok`。若失敗，區分 Wi-Fi／DNS、TLS／憑證、HTTP 錯誤或頁面不呈現；不關閉憑證檢查、不放寬正式 TLS。僅隔離環境的明文測試不算通過。
- [ ] 任一台不可用或未通過時，記為阻塞正式實機驗收；本機功能與自動測試仍可繼續。單獨提交有證據的驗收紀錄，訊息 `docs: record Lite device connectivity checks`。

### 任務 1：建立隔離的 Lite 登入與登出

**檔案：** `LiteEndpoints.cs`、`Program.cs`、`LiteSessionStore.cs`、`LitePages.cs`、`LiteTestHost.cs`、`LiteAuthTests.cs`、`AnnaHub.Tests.csproj`（完整位置見檔案分工）。

**介面：** `public static IEndpointRouteBuilder MapLiteEndpoints(this IEndpointRouteBuilder endpoints)`；`public sealed record LiteSession(string Id, DateTimeOffset ExpiresAt)`；`LiteSessionStore(TimeProvider clock)` 提供 `LiteSession Create()`、`LiteSession? Find(string? id)`、`void Revoke(string id)`。`LitePages.Login(string csrf, string? error)` 回傳 `string`，`csrf` 是 ASP.NET antiforgery 的表單權杖。

- [ ] 寫 `LiteAuthTests` 走實際路由，使用 TestServer、固定測試權杖與可前進的 `TimeProvider`，不接 DB；`HttpClient` 不自動跟隨重導向，以 HTTPS URL 執行並在測試間隔離 Cookie。將下列條件寫成斷言：`LoginRequiresConfigurationAndHttps`：`Assert.Equal(503, missingConfig)`、`Assert.Equal(403, cleartextWithUntrustedForwardedProto)`、`Assert.Equal(401, wrongToken)`；`LoginDoesNotExposeCredential`：`Assert.Equal(303, successfulPost)`、`Assert.Equal("/lite/", location)`、Cookie 含 `HttpOnly`、`Secure`、`Path=/lite` 且不含原權杖、回應含 `no-store`；`LogoutAndExpiryInvalidateSession`：無效 CSRF 回 `400`、帶 CSRF 登出後重播 Cookie 與時鐘前進 30 分鐘後的 Cookie 均回登入頁；`LoginIsRateLimited`：同一測試來源第 11 次登入 POST 回 `429`。
- [ ] 跑 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release --filter FullyQualifiedName~LiteAuthTests`；確認新增介面或路由尚不存在，因此紅燈。
- [ ] 實作 `/lite/` 的 GET、`/lite/login` 與 `/lite/logout` 的 POST。安全判斷用 `Request.IsHttps`，不讀未驗證的轉發標頭；反代環境須讓應用收到 HTTPS，或依 ASP.NET 設定受信任代理後才採信。登入 POST 使用既有 `Hub:ClientToken`／`ANNAHUB_CLIENT_TOKEN` 配置慣例，沒有配置或空白時拒絕；不可讀查詢字串的憑證。所有 POST 手動驗證 ASP.NET antiforgery，Cookie 與 HTML 表單都限定 Lite；登入每來源每分鐘 10 次，拒絕時不排隊。會話用 30 分鐘絕對到期的不透明 ID，單實例記憶體最多 256 個、清除到期項目，容量滿時回 `503`；重啟須重新登入。應用先用暫時的已登入頁取代會話列表。
- [ ] 重跑同一命令，預期 `LiteAuthTests` 全綠；確認設定無效的正式狀態不會落回匿名模式，提交 `feat: add isolated Lite login and sessions`。

### 任務 2：最近會話、歷史分頁和手動刷新

**檔案：** `LiteEndpoints.cs`、`LiteHub.cs`、`LitePages.cs`、`PgHubRepository.cs`、`Program.cs`、`LiteTestHost.cs`、`LiteReadTests.cs`。

**介面：** `LiteHub(Func<HubRequest, CancellationToken, Task<HubResponse>> rpc, Func<string, string, CancellationToken, Task<bool>> chatExists)`；`Task<HubPageResult<HubChatDto>> ChatsAsync(string? cursor, CancellationToken ct)`；`Task<bool> ChatExistsAsync(string platform, string chatId, CancellationToken ct)`；`Task<HubPageResult<HubMessageDto>> HistoryAsync(string platform, string chatId, string? cursor, CancellationToken ct)`。`PgHubRepository.ChatExistsAsync(string platform, string chatId, CancellationToken ct)` 回 `Task<bool>`。HTML 方法 `LitePages.Chats(HubPageResult<HubChatDto> page, string csrf)` 和 `LitePages.Chat(string platform, string chatId, HubPageResult<HubMessageDto> page, bool isLatest)` 都回 `string`。

- [ ] 寫 `LiteReadTests`，讓假 Hub 紀錄請求並回實際 DTO 序列化形狀。`PagesForwardCursorAndLimit`：`Assert.Equal(25, (int)request.Params["limit"])`，比對 `chat_id` 及 `cursor` 原值，輸出不超過 25 筆且 `has_more=true` 但缺游標時無下一頁。`HtmlEscapesTextAndDoesNotLoadMedia`：`Assert.Contains("&lt;script&gt;", html)`、`Assert.DoesNotContain("<script", html)`、`Assert.DoesNotContain("<img", html)`，含 `@`、`:`、`&` 的 ID 跟隨連結後不變。`HistoryKeepsCacheButShowsIncomplete`：快取文字仍顯示，「歷史暫時未載完」可見；空快取且暫時失敗不顯示「沒有訊息」。`UnknownChatIsNotSentToAdapter`：`Assert.Equal(404, status)`、假 Hub 未收到歷史請求。
- [ ] 跑 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release --filter FullyQualifiedName~LiteReadTests`，確認功能尚未實作。
- [ ] 將 `/lite/?cursor=…` 改為最近會話，新增 `/lite/chat?platform=…&chat_id=…&cursor=…`。存在性用 `hub_chats` 的 `chat_key`、`BuildChatKey` 與參數化 `SELECT EXISTS`，維持 `IHubRepository` 不變：DI 註冊具體 `PgHubRepository` 並從既有介面映射到同一實例。所有讀取限制 `limit=25`，固定 action 呼叫 `HubRouterService.HandleClientRpcAsync`；RPC `Ok=false`、資料形狀異常或 DB 讀取失敗回 `503` 通用提示。對 `retryable`、`complete=false` 或非空 `error` 顯示不完整狀態，不外顯上游錯誤原文。由頁面集中編碼 HTML、分開編碼查詢參數，按時間順序顯示訊息；非文字顯示「[非文字訊息]」。最新頁可「刷新會話」，歷史頁可「回到最新」，均不帶舊游標。
- [ ] 跑 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release --filter 'FullyQualifiedName~LiteReadTests|FullyQualifiedName~LiteAuthTests'`，預期全綠；提交 `feat: render Lite chat lists and history`。

### 任務 3：文字發送、去重與結果不明提示

**檔案：** `LiteEndpoints.cs`、`LitePages.cs`、`LiteHub.cs`、`LiteSessionStore.cs`、`LiteSendTests.cs`。

**介面：** 在既有 `LiteHub` 新增 `Task<bool> SendTextAsync(string platform, string chatId, string text, string submissionId, CancellationToken ct)`；在 `LiteSessionStore` 新增 `string IssueSubmission(LiteSession session, string platform, string chatId)`、`bool TryConsumeSubmission(LiteSession session, string platform, string chatId, string submissionId)`；將 `LitePages.Chat` 增加 `string? csrf, string? submissionId` 參數，僅在兩者皆已提供時繪製發送表單。

- [ ] 寫 `LiteSendTests`：`SuccessfulSendUsesPostRedirectGet` 比對 action `messages.send`、`text` 為 `"測試\n第二行"`、`client_msg_id` 為提交 ID、無 `segments`，`Assert.Equal(303, status)` 且跟隨 GET 之後發送呼叫仍 `Assert.Single(sends)`。`ConcurrentDuplicateOnlyCallsHubOnce` 用 `TaskCompletionSource` 暫停第一筆假上游，確認第二次同 token 回 `409`，最終仍 `Assert.Single(sends)`。`UnknownOutcomeIsNotRetried` 模擬逾時及 Hub `Ok=false`，`Assert.Contains("請先刷新確認", html)` 且 `Assert.Single(sends)`。`SendRejectsInvalidFormsAndRateLimits` 確認 GET、空白、超過 2,000 UTF-16 單位、CSRF 錯誤、跨會話／聊天室 token 與每分鐘第 11 筆均不呼叫發送。
- [ ] 跑 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release --filter FullyQualifiedName~LiteSendTests`，確認紅燈。
- [ ] 在最新且讀取成功的會話頁呈現文字表單，POST `/lite/send`。先驗證登入、CSRF、表單（單一欄位值；保留換行、規範 CRLF 為 LF；空白或超過 2,000 字元回 `400`）、目標存在，再原子消耗提交 ID；session 與平台／會話不符、過期或重複回 `409`。提交 ID 有效 10 分鐘，每會話保留最多 32 個未使用 ID，超限淘汰最舊項；登入及發送表單上限 64 KiB。發送每會話 10 次／分鐘，不排隊。成功 `303` 到會話最新頁，`messages.send` 只帶 `chat_id`、`text`、`client_msg_id`。上游失敗、逾時或回覆不明一律提示「傳送結果未確認，請先刷新確認」，只提供返回會話連結，不自動重試；以 30 秒取消等待，承認已送往上游的動作不保證可取消。
- [ ] 跑完整 `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release`，預期舊測試與 Lite 測試全綠；提交 `feat: send Lite text with one-use submissions`。

### 任務 4：確認現有入口不受影響，完成實機驗收

**檔案：** `docs/LITE_VALIDATION.md`；兩台通過後才更新 AnnaHub 與 AnnaMessagerNext 各自的 `TODO.md`。

- [ ] 在配置測試帳號的部署上確認 `/web/` 仍回原入口，並用現有 Hub 客戶端連 `/ws` 完成一次 `auth.info`。以現代瀏覽器關閉 JavaScript 走完 Lite 流程；再請持有人用兩台內建瀏覽器重做：登入 → 選會話 → 翻歷史 → 回最新 → 送中文／換行 → 刷新看到回覆。從接收端確認刷新不會重送、窄螢幕可閱讀，並記錄日期與各台結果。
- [ ] 兩台未全通過時，列出具體失敗步驟，維持「待驗證」。兩台都通過才更新兩邊 TODO；把後續自動輪詢／入口導向獨立保留，Xperia Play 與 iOS 9 標為待測，並對齊已完成的 Web Push 狀態。各專案的文件各自提交，訊息 `docs: record AnnaHub Lite validation status`。
