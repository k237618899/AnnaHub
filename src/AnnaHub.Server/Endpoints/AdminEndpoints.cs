using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Core.Adapters.OneBot11;
using AnnaHub.Core.Adapters.Teams;
using AnnaHub.Core.Adapters.Telegram;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Security;
using Fido2NetLib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace AnnaHub.Server.Endpoints
{
    public static class AdminEndpoints
    {
        private static readonly Regex PlatformNameRegex = new("^[a-z0-9_-]{1,32}$", RegexOptions.Compiled);

        private static bool TryNormalizePlatform(string? raw, out string normalized)
        {
            normalized = (raw ?? string.Empty).Trim().ToLowerInvariant();
            return PlatformNameRegex.IsMatch(normalized);
        }

        public sealed record LoginRequest(string Password);
        public sealed record PasskeyRegisterRequest(string ChallengeId, AuthenticatorAttestationRawResponse Attestation, string? DeviceName);
        public sealed record PasskeyLoginRequest(string ChallengeId, AuthenticatorAssertionRawResponse Assertion);
        public sealed record AdapterUpsertRequest(bool Enabled, JsonElement Config);
        public sealed record AuthInputRequest(string? Password, string? Code);
        public sealed record OneDriveAuthCompleteRequest(string? CodeOrUrl);

        private const string OneDriveClientId = "d50ca740-c83f-4d1b-b616-12c519384f0c";
        private const string OneDriveRedirectUri = "https://login.microsoftonline.com/common/oauth2/nativeclient";
        private const string OneDriveScope = "Files.ReadWrite Files.ReadWrite.All Sites.ReadWrite.All offline_access";
        private static readonly HttpClient OneDriveOAuthHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

        public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/setup/api");

            group.AddEndpointFilter(async (context, next) =>
            {
                var cfg = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                bool allowLanOnly = cfg.GetValue("Hub:AllowLanOnly", true);
                var trustedProxies = ParseTrustedProxies(cfg["Hub:TrustedProxies"]);

                if (!AdminLanFilter.IsLanRequest(context.HttpContext, allowLanOnly, trustedProxies))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return await next(context).ConfigureAwait(false);
            });

            group.MapGet("/status", async (HttpContext ctx, AdminAuthService auth, IHubRepository repo, CancellationToken ct) =>
            {
                bool authenticated = auth.IsAuthenticated(ctx);
                bool hasPassword = await auth.HasPasswordConfiguredAsync(ct).ConfigureAwait(false);
                var passkeys = await repo.ListPasskeysAsync(ct).ConfigureAwait(false);
                return Results.Ok(new
                {
                    authenticated,
                    hasPassword,
                    passkeyCount = passkeys.Count
                });
            });

            group.MapPost("/login", async (HttpContext ctx, LoginRequest req, AdminAuthService auth, CancellationToken ct) =>
            {
                if (req == null || string.IsNullOrEmpty(req.Password))
                {
                    return Results.BadRequest(new { error = "Password is required." });
                }

                bool ok = await auth.VerifyOrBootstrapPasswordAsync(req.Password, ct).ConfigureAwait(false);
                if (!ok)
                {
                    return Results.Unauthorized();
                }

                string token = auth.CreateSessionToken();
                auth.SetSessionCookie(ctx, token);
                return Results.Ok(new { ok = true });
            });

            group.MapPost("/logout", (HttpContext ctx, AdminAuthService auth) =>
            {
                auth.ClearSessionCookie(ctx);
                return Results.Ok(new { ok = true });
            });

            group.MapPost("/passkey/register-options", async (HttpContext ctx, AdminAuthService auth, CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                var (challengeId, options) = await auth.CreateRegisterOptionsAsync(ctx, ct).ConfigureAwait(false);
                return Results.Ok(new { challengeId, options });
            });

            group.MapPost("/passkey/register", async (HttpContext ctx, PasskeyRegisterRequest req, AdminAuthService auth, CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (req == null || string.IsNullOrWhiteSpace(req.ChallengeId) || req.Attestation == null)
                {
                    return Results.BadRequest(new { error = "Invalid passkey registration payload." });
                }

                var record = await auth.CompleteRegistrationAsync(ctx, req.ChallengeId, req.Attestation, req.DeviceName, ct).ConfigureAwait(false);
                return Results.Ok(new { ok = true, credentialId = record.CredentialId, deviceName = record.DeviceName });
            });

            group.MapPost("/passkey/login-options", async (HttpContext ctx, AdminAuthService auth, CancellationToken ct) =>
            {
                var (challengeId, options) = await auth.CreateLoginOptionsAsync(ctx, ct).ConfigureAwait(false);
                return Results.Ok(new { challengeId, options });
            });

            group.MapPost("/passkey/login", async (HttpContext ctx, PasskeyLoginRequest req, AdminAuthService auth, CancellationToken ct) =>
            {
                if (req == null || string.IsNullOrWhiteSpace(req.ChallengeId) || req.Assertion == null)
                {
                    return Results.BadRequest(new { error = "Invalid passkey login payload." });
                }

                bool ok = await auth.CompleteLoginAsync(ctx, req.ChallengeId, req.Assertion, ct).ConfigureAwait(false);
                if (!ok)
                {
                    return Results.Unauthorized();
                }

                string token = auth.CreateSessionToken();
                auth.SetSessionCookie(ctx, token);
                return Results.Ok(new { ok = true });
            });

            group.MapGet("/adapters", async (HttpContext ctx, AdminAuthService auth, IHubRepository repo, HubRouterService router, CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                var configs = await repo.GetAdapterConfigsAsync(ct).ConfigureAwait(false);
                var configMap = configs.ToDictionary(c => c.Platform, StringComparer.OrdinalIgnoreCase);
                var liveAdapters = router.GetAdapters().ToDictionary(a => a.Platform, StringComparer.OrdinalIgnoreCase);

                var platforms = configMap.Keys.Union(liveAdapters.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(p => p);
                var items = platforms.Select(p =>
                {
                    configMap.TryGetValue(p, out var cfg);
                    liveAdapters.TryGetValue(p, out var adapter);
                    return new
                    {
                        platform = p,
                        enabled = cfg?.Enabled ?? (adapter != null),
                        status = adapter?.Status.ToString() ?? AdapterStatus.Disconnected.ToString(),
                        selfId = adapter?.SelfId,
                        selfDisplayName = adapter?.SelfDisplayName,
                        hasQr = !string.IsNullOrEmpty(adapter?.QrCodeData),
                        requires2FA = adapter is IInteractiveAuthAdapter ia && ia.RequiresTwoFactorPassword,
                        authPrompt = adapter is IInteractiveAuthAdapter iaPrompt ? iaPrompt.AuthPrompt : null,
                        updatedAtMs = cfg?.UpdatedAtMs ?? 0
                    };
                });

                return Results.Ok(new { adapters = items });
            });

            group.MapGet("/adapters/{platform}", async (
                string platform,
                HttpContext ctx,
                AdminAuthService auth,
                IHubRepository repo,
                SecretBox secretBox,
                CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                var configs = await repo.GetAdapterConfigsAsync(ct).ConfigureAwait(false);
                var cfg = configs.FirstOrDefault(c => string.Equals(c.Platform, normalizedPlatform, StringComparison.OrdinalIgnoreCase));
                if (cfg == null)
                {
                    return Results.NotFound(new { error = "Adapter config not found." });
                }

                string rawJson = "{}";
                try
                {
                    rawJson = secretBox.Decrypt(cfg.ConfigJsonEncrypted);
                }
                catch
                {
                    rawJson = "{}";
                }

                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson);
                return Results.Ok(new
                {
                    platform = normalizedPlatform,
                    enabled = cfg.Enabled,
                    config = doc.RootElement.Clone()
                });
            });

            group.MapPut("/adapters/{platform}", async (
                string platform,
                AdapterUpsertRequest req,
                HttpContext ctx,
                AdminAuthService auth,
                IHubRepository repo,
                HubRouterService router,
                SecretBox secretBox,
                IHubMediaStore mediaStore,
                MediaProxyService mediaProxy,
                CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                string rawJson = req.Config.ValueKind == JsonValueKind.Undefined ? "{}" : req.Config.GetRawText();
                string encrypted = secretBox.Encrypt(rawJson);

                var record = new AdapterConfigRecord(
                    normalizedPlatform,
                    req.Enabled,
                    encrypted,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                await repo.SaveAdapterConfigAsync(record, ct).ConfigureAwait(false);

                var existing = router.GetAdapter(normalizedPlatform);
                if (existing != null)
                {
                    await existing.StopAsync(ct).ConfigureAwait(false);
                    router.UnregisterAdapter(normalizedPlatform);
                }

                if (req.Enabled)
                {
                    var adapter = CreateBuiltInAdapter(normalizedPlatform, rawJson, repo, mediaStore, mediaProxy);
                    if (adapter != null)
                    {
                        router.RegisterAdapter(adapter);
                        await adapter.StartAsync(ct).ConfigureAwait(false);
                    }
                }

                return Results.Ok(new { ok = true, platform = normalizedPlatform, enabled = req.Enabled });
            });

            group.MapDelete("/adapters/{platform}", async (
                string platform,
                HttpContext ctx,
                AdminAuthService auth,
                IHubRepository repo,
                HubRouterService router,
                CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                var existing = router.GetAdapter(normalizedPlatform);
                if (existing != null)
                {
                    await existing.StopAsync(ct).ConfigureAwait(false);
                    router.UnregisterAdapter(normalizedPlatform);
                }

                bool deleted = await repo.DeleteAdapterConfigAsync(normalizedPlatform, ct).ConfigureAwait(false);
                return Results.Ok(new { ok = true, deleted });
            });

            group.MapPost("/adapters/{platform}/reconnect", async (
                string platform,
                HttpContext ctx,
                AdminAuthService auth,
                HubRouterService router,
                CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                var adapter = router.GetAdapter(normalizedPlatform);
                if (adapter == null)
                {
                    return Results.NotFound(new { error = "Adapter not registered." });
                }

                await adapter.StopAsync(ct).ConfigureAwait(false);
                await adapter.StartAsync(ct).ConfigureAwait(false);
                return Results.Ok(new { ok = true, status = adapter.Status.ToString() });
            });

            group.MapPost("/adapters/{platform}/auth-input", (
                string platform,
                AuthInputRequest req,
                HttpContext ctx,
                AdminAuthService auth,
                HubRouterService router) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                var adapter = router.GetAdapter(normalizedPlatform);
                if (adapter == null)
                {
                    return Results.NotFound(new { error = "Adapter not registered." });
                }

                if (adapter is not IInteractiveAuthAdapter interactive)
                {
                    return Results.BadRequest(new { error = "Adapter does not support interactive authentication." });
                }

                if (!string.IsNullOrEmpty(req?.Password))
                {
                    if (!interactive.SubmitTwoFactorPassword(req.Password))
                    {
                        return Results.Conflict(new { error = "Adapter is not currently awaiting a 2FA password." });
                    }
                    return Results.Ok(new { ok = true, submitted = "password" });
                }

                if (!string.IsNullOrWhiteSpace(req?.Code))
                {
                    if (!interactive.SubmitVerificationCode(req.Code))
                    {
                        return Results.Conflict(new { error = "Adapter is not currently awaiting a verification code." });
                    }
                    return Results.Ok(new { ok = true, submitted = "code" });
                }

                return Results.BadRequest(new { error = "password or code is required." });
            });

            group.MapGet("/qr/{platform}", (string platform, HttpContext ctx, AdminAuthService auth, HubRouterService router) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                if (!TryNormalizePlatform(platform, out string normalizedPlatform))
                {
                    return Results.BadRequest(new { error = "Invalid platform name." });
                }

                var adapter = router.GetAdapter(normalizedPlatform);
                if (adapter == null)
                {
                    return Results.NotFound(new { error = "Adapter not found." });
                }

                bool requires2FA = adapter is IInteractiveAuthAdapter ia && ia.RequiresTwoFactorPassword;
                string? authPrompt = adapter is IInteractiveAuthAdapter iaPrompt ? iaPrompt.AuthPrompt : null;

                return Results.Ok(new
                {
                    platform = adapter.Platform,
                    status = adapter.Status.ToString(),
                    qrCodeData = adapter.QrCodeData,
                    requires2FA,
                    authPrompt
                });
            });

            group.MapGet("/teams/onedrive-auth/url", (HttpContext ctx, AdminAuthService auth) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                string confDir = Environment.GetEnvironmentVariable("ANNAHUB_ONEDRIVE_CONF_DIR") ?? "/bridge/onedrive-conf";
                bool confDirExists = Directory.Exists(confDir);
                bool authorized = confDirExists && File.Exists(Path.Combine(confDir, "refresh_token"));
                string authorizeUrl =
                    "https://login.microsoftonline.com/common/oauth2/v2.0/authorize" +
                    $"?client_id={Uri.EscapeDataString(OneDriveClientId)}" +
                    $"&scope={Uri.EscapeDataString(OneDriveScope)}" +
                    "&response_type=code" +
                    $"&redirect_uri={Uri.EscapeDataString(OneDriveRedirectUri)}";

                return Results.Ok(new
                {
                    authorized,
                    confDirExists,
                    authorizeUrl
                });
            });

            group.MapPost("/teams/onedrive-auth/complete", async (
                OneDriveAuthCompleteRequest req,
                HttpContext ctx,
                AdminAuthService auth,
                CancellationToken ct) =>
            {
                if (!auth.IsAuthenticated(ctx))
                {
                    return Results.Unauthorized();
                }

                string code = ExtractOAuthCode(req?.CodeOrUrl);
                if (string.IsNullOrWhiteSpace(code))
                {
                    return Results.BadRequest(new { error = "Please paste the redirect URL containing ?code=... or the authorization code." });
                }

                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = OneDriveClientId,
                    ["scope"] = OneDriveScope,
                    ["code"] = code,
                    ["redirect_uri"] = OneDriveRedirectUri,
                    ["grant_type"] = "authorization_code"
                });

                using var resp = await OneDriveOAuthHttp.PostAsync(
                    "https://login.microsoftonline.com/common/oauth2/v2.0/token",
                    form,
                    ct).ConfigureAwait(false);

                string respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string errDetail = respBody;
                    try
                    {
                        using var errDoc = JsonDocument.Parse(respBody);
                        if (errDoc.RootElement.TryGetProperty("error_description", out var ed))
                        {
                            errDetail = ed.GetString() ?? respBody;
                        }
                    }
                    catch { }
                    return Results.BadRequest(new { error = $"Microsoft token exchange failed ({(int)resp.StatusCode}): {errDetail}" });
                }

                string? refreshToken = null;
                using (var doc = JsonDocument.Parse(respBody))
                {
                    if (doc.RootElement.TryGetProperty("refresh_token", out var rt))
                    {
                        refreshToken = rt.GetString();
                    }
                }

                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    return Results.BadRequest(new { error = "Microsoft response did not contain a refresh_token." });
                }

                string confDir = Environment.GetEnvironmentVariable("ANNAHUB_ONEDRIVE_CONF_DIR") ?? "/bridge/onedrive-conf";
                Directory.CreateDirectory(confDir);
                string tokenPath = Path.Combine(confDir, "refresh_token");
                await File.WriteAllTextAsync(tokenPath, refreshToken.Trim(), new UTF8Encoding(false), ct).ConfigureAwait(false);
                try
                {
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(tokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                }
                catch { }

                return Results.Ok(new { ok = true, message = "OneDrive authorized! The onedrive container will pick up the token automatically." });
            });

            return app;
        }

        private static string ExtractOAuthCode(string? raw)
        {
            string s = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(s)) return string.Empty;

            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
                {
                    string query = uri.Query.TrimStart('?');
                    foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = part.IndexOf('=');
                        if (eq > 0 && string.Equals(part.Substring(0, eq), "code", StringComparison.OrdinalIgnoreCase))
                        {
                            return Uri.UnescapeDataString(part.Substring(eq + 1));
                        }
                    }
                }
                return string.Empty;
            }

            if (s.StartsWith("code=", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(s.Substring(5));
            }
            return s;
        }

        public static IPlatformAdapter? CreateBuiltInAdapter(
            string platform,
            string configJson,
            IHubRepository repository,
            IHubMediaStore? mediaStore = null,
            MediaProxyService? mediaProxy = null)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson);
            var root = doc.RootElement;

            switch (platform.Trim().ToLowerInvariant())
            {
                case "qq":
                {
                    string wsUrl = root.TryGetProperty("wsUrl", out var u) ? u.GetString() ?? "ws://127.0.0.1:3001" : "ws://127.0.0.1:3001";
                    string? token = root.TryGetProperty("accessToken", out var t) ? t.GetString() : null;
                    string cursorMode = root.TryGetProperty("historyCursorMode", out var cm) ? cm.GetString() ?? "auto" : "auto";
                    return new OneBot11HubAdapter(wsUrl, token, repository, cursorMode, mediaStore);
                }
                case "teams":
                {
                    string remoteOrDir = root.TryGetProperty("rcloneRemote", out var r) && !string.IsNullOrWhiteSpace(r.GetString())
                        ? r.GetString()!
                        : (root.TryGetProperty("bridgeDir", out var d) ? d.GetString() ?? "/opt/teams-bridge/data" : "/opt/teams-bridge/data");
                    bool useRclone = root.TryGetProperty("useRclone", out var ur)
                        ? ur.GetBoolean()
                        : remoteOrDir.Contains(':');
                    bool useWebhookSend = root.TryGetProperty("useWebhookSend", out var uws) && uws.GetBoolean();
                    string? sendWebhookUrl = root.TryGetProperty("sendWebhookUrl", out var swu) ? swu.GetString() : null;
                    string? fetchFileWebhookUrl = root.TryGetProperty("fetchFileWebhookUrl", out var ffw) ? ffw.GetString() : null;
                    return new TeamsHubAdapter(remoteOrDir, useRclone, repository, mediaStore, useWebhookSend, sendWebhookUrl, fetchFileWebhookUrl: fetchFileWebhookUrl);
                }
                case "telegram":
                {
                    var tgConfig = TelegramAdapterConfig.Parse(configJson);
                    return new TelegramHubAdapter(tgConfig, repository, mediaStore, mediaProxy);
                }
                default:
                    return null;
            }
        }

        private static HashSet<IPAddress>? ParseTrustedProxies(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var set = new HashSet<IPAddress>();
            foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IPAddress.TryParse(part, out var ip))
                {
                    set.Add(ip);
                }
            }
            return set.Count > 0 ? set : null;
        }
    }
}
