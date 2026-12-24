using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using Microsoft.Extensions.Logging;
using Npgsql;
using WebPush;

namespace AnnaHub.Server.Push
{
    public sealed class WebPushService
    {
        private sealed record VapidKeyFile(string PublicKey, string PrivateKey, string Subject);
        private sealed record PushSubscriptionRecord(string Endpoint, string P256dh, string Auth, bool MuteGroups);

        private readonly NpgsqlDataSource _dataSource;
        private readonly ILogger<WebPushService> _logger;
        private readonly VapidDetails _vapid;
        private readonly WebPushClient _client = new();

        public string PublicKey => _vapid.PublicKey;

        public WebPushService(
            NpgsqlDataSource dataSource,
            string keyDirectory,
            ILogger<WebPushService> logger)
        {
            _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _vapid = LoadOrCreateVapidDetails(keyDirectory);
        }

        private static VapidDetails LoadOrCreateVapidDetails(string keyDirectory)
        {
            string? envPublic = Environment.GetEnvironmentVariable("ANNAHUB_VAPID_PUBLIC_KEY");
            string? envPrivate = Environment.GetEnvironmentVariable("ANNAHUB_VAPID_PRIVATE_KEY");
            string subject = Environment.GetEnvironmentVariable("ANNAHUB_VAPID_SUBJECT") ?? "mailto:admin@annahub.local";

            if (!string.IsNullOrWhiteSpace(envPublic) && !string.IsNullOrWhiteSpace(envPrivate))
            {
                return new VapidDetails(subject, envPublic.Trim(), envPrivate.Trim());
            }

            Directory.CreateDirectory(keyDirectory);
            string keyPath = Path.Combine(keyDirectory, ".vapid-keys.json");
            if (File.Exists(keyPath))
            {
                try
                {
                    var existing = JsonSerializer.Deserialize<VapidKeyFile>(File.ReadAllText(keyPath));
                    if (existing != null &&
                        !string.IsNullOrWhiteSpace(existing.PublicKey) &&
                        !string.IsNullOrWhiteSpace(existing.PrivateKey))
                    {
                        return new VapidDetails(
                            string.IsNullOrWhiteSpace(existing.Subject) ? subject : existing.Subject,
                            existing.PublicKey,
                            existing.PrivateKey);
                    }
                }
                catch
                {
                    // Fall through to regenerate
                }
            }

            var generated = VapidHelper.GenerateVapidKeys();
            var fileObj = new VapidKeyFile(generated.PublicKey, generated.PrivateKey, subject);
            File.WriteAllText(keyPath, JsonSerializer.Serialize(fileObj));
            return new VapidDetails(subject, generated.PublicKey, generated.PrivateKey);
        }

        public async Task SaveSubscriptionAsync(string endpoint, string p256dh, string auth, string userAgent, bool muteGroups = false, CancellationToken ct = default)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const string sql = """
                INSERT INTO hub_push_subscriptions (endpoint, p256dh, auth, user_agent, mute_groups, created_at_ms, updated_at_ms)
                VALUES (@endpoint, @p256dh, @auth, @user_agent, @mute_groups, @now_ms, @now_ms)
                ON CONFLICT (endpoint) DO UPDATE SET
                    p256dh = EXCLUDED.p256dh,
                    auth = EXCLUDED.auth,
                    user_agent = EXCLUDED.user_agent,
                    mute_groups = EXCLUDED.mute_groups,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("endpoint", endpoint);
            cmd.Parameters.AddWithValue("p256dh", p256dh);
            cmd.Parameters.AddWithValue("auth", auth);
            cmd.Parameters.AddWithValue("user_agent", userAgent ?? string.Empty);
            cmd.Parameters.AddWithValue("mute_groups", muteGroups);
            cmd.Parameters.AddWithValue("now_ms", nowMs);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task UpdateSubscriptionPreferencesAsync(string endpoint, bool muteGroups, CancellationToken ct = default)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const string sql = """
                UPDATE hub_push_subscriptions
                SET mute_groups = @mute_groups, updated_at_ms = @now_ms
                WHERE endpoint = @endpoint;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("endpoint", endpoint);
            cmd.Parameters.AddWithValue("mute_groups", muteGroups);
            cmd.Parameters.AddWithValue("now_ms", nowMs);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task RemoveSubscriptionAsync(string endpoint, CancellationToken ct = default)
        {
            const string sql = "DELETE FROM hub_push_subscriptions WHERE endpoint = @endpoint;";
            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("endpoint", endpoint);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public void EnqueueIncomingMessagePush(HubMessageDto msg)
        {
            if (msg == null || msg.IsOutgoing || string.IsNullOrWhiteSpace(msg.ChatId))
            {
                return;
            }

            _ = Task.Run(() => SendForMessageAsync(msg));
        }

        private async Task SendForMessageAsync(HubMessageDto msg)
        {
            try
            {
                // Check if chat is muted in DB and whether it is a group/channel before sending push
                string? chatTitle = null;
                string? chatType = null;
                bool isMuted = false;
                const string chatSql = "SELECT title, chat_type, is_muted FROM hub_chats WHERE platform = @platform AND chat_id = @chat_id LIMIT 1;";
                await using (var chatCmd = _dataSource.CreateCommand(chatSql))
                {
                    chatCmd.Parameters.AddWithValue("platform", msg.Platform ?? string.Empty);
                    chatCmd.Parameters.AddWithValue("chat_id", msg.ChatId ?? string.Empty);
                    await using var reader = await chatCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        chatTitle = reader.IsDBNull(0) ? null : reader.GetString(0);
                        chatType = reader.IsDBNull(1) ? null : reader.GetString(1);
                        isMuted = !reader.IsDBNull(2) && reader.GetBoolean(2);
                    }
                }

                if (isMuted)
                {
                    return;
                }

                bool isGroupLike = IsGroupLike(chatType, msg.ChatId);

                var subs = new List<PushSubscriptionRecord>();
                const string subSql = "SELECT endpoint, p256dh, auth, mute_groups FROM hub_push_subscriptions;";
                await using (var subCmd = _dataSource.CreateCommand(subSql))
                await using (var reader = await subCmd.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        subs.Add(new PushSubscriptionRecord(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            !reader.IsDBNull(3) && reader.GetBoolean(3)));
                    }
                }

                if (subs.Count == 0)
                {
                    return;
                }

                string preview = BuildPreview(msg);
                string title = !string.IsNullOrWhiteSpace(chatTitle)
                    ? chatTitle!
                    : (!string.IsNullOrWhiteSpace(msg.SenderName) ? msg.SenderName : msg.ChatId);
                string body = !string.IsNullOrWhiteSpace(msg.SenderName) && !string.Equals(title, msg.SenderName, StringComparison.Ordinal)
                    ? $"{msg.SenderName}: {preview}"
                    : preview;

                string payload = JsonSerializer.Serialize(new
                {
                    title,
                    body,
                    chat_id = msg.ChatId,
                    url = $"/web/?chat_id={Uri.EscapeDataString(msg.ChatId)}"
                });

                foreach (var sub in subs)
                {
                    if (isGroupLike && sub.MuteGroups)
                    {
                        continue;
                    }
                    try
                    {
                        var pushSub = new PushSubscription(sub.Endpoint, sub.P256dh, sub.Auth);
                        await _client.SendNotificationAsync(pushSub, payload, _vapid).ConfigureAwait(false);
                    }
                    catch (WebPushException ex) when (ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
                    {
                        await RemoveSubscriptionAsync(sub.Endpoint).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "WebPush send failed for endpoint host {Host}", TryGetHost(sub.Endpoint));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WebPush dispatch failed for {ChatId}", msg.ChatId);
            }
        }

        private static bool IsGroupLike(string? chatType, string? chatId)
        {
            string t = (chatType ?? string.Empty).ToLowerInvariant();
            if (t == "group" || t == "channel") return true;
            string id = (chatId ?? string.Empty).ToLowerInvariant();
            return id.Contains(":group:") || id.Contains(":channel:") || id.EndsWith("@g.us") || id.EndsWith("@thread.v2");
        }

        private static string TryGetHost(string endpoint)
        {
            return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host : "unknown";
        }

        private static string BuildPreview(HubMessageDto msg)
        {
            if (msg.Segments == null || msg.Segments.Count == 0)
            {
                return "[新訊息]";
            }

            var parts = new List<string>();
            foreach (var seg in msg.Segments)
            {
                if (seg == null) continue;
                switch (seg.Type)
                {
                    case "text":
                        if (!string.IsNullOrWhiteSpace(seg.Text)) parts.Add(seg.Text.Trim());
                        break;
                    case "image":
                        parts.Add("[圖片]");
                        break;
                    case "video":
                        parts.Add("[影片]");
                        break;
                    case "audio":
                        parts.Add("[語音]");
                        break;
                    case "file":
                        parts.Add("[檔案]");
                        break;
                    case "reply":
                        parts.Add("[回覆]");
                        break;
                    case "forward":
                        parts.Add("[轉發]");
                        break;
                }
            }

            string joined = string.Join(" ", parts).Trim();
            if (string.IsNullOrEmpty(joined)) return "[新訊息]";
            return joined.Length > 120 ? joined.Substring(0, 120) + "..." : joined;
        }
    }
}
