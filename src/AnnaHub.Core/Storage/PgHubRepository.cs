using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using Newtonsoft.Json;
using Npgsql;
using NpgsqlTypes;

namespace AnnaHub.Core.Storage
{
    public sealed class PgHubRepository : IHubRepository
    {
        private readonly NpgsqlDataSource _dataSource;

        public PgHubRepository(NpgsqlDataSource dataSource)
        {
            _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        }

        public static string BuildChatKey(string platform, string chatId) => $"{StripNul(platform)}:{StripNul(chatId)}";

        internal static string StripNul(string? value)
            => string.IsNullOrEmpty(value) ? string.Empty : value.Replace("\0", string.Empty);

        /// <summary>
        /// Strips raw NUL bytes and JSON-escaped \u0000 sequences without corrupting
        /// literal user text "\u0000" (serialized as \\u0000 with an odd backslash run).
        /// </summary>
        public static string StripJsonNul(string json)
        {
            if (string.IsNullOrEmpty(json)) return "[]";
            if (!json.Contains('\0') && !json.Contains("\\u0000", StringComparison.OrdinalIgnoreCase))
            {
                return json;
            }

            var sb = new StringBuilder(json.Length);
            int i = 0;
            while (i < json.Length)
            {
                char ch = json[i];
                if (ch == '\0')
                {
                    i++;
                    continue;
                }

                if (ch == '\\')
                {
                    int runEnd = i;
                    while (runEnd < json.Length && json[runEnd] == '\\')
                    {
                        runEnd++;
                    }
                    int runLen = runEnd - i;
                    bool isUnicodeNul = runEnd + 5 <= json.Length &&
                                        (json[runEnd] == 'u' || json[runEnd] == 'U') &&
                                        json[runEnd + 1] == '0' &&
                                        json[runEnd + 2] == '0' &&
                                        json[runEnd + 3] == '0' &&
                                        json[runEnd + 4] == '0';
                    if (isUnicodeNul && (runLen % 2 == 1))
                    {
                        // Keep any preceding paired backslashes, drop only the unescaped \u0000 token.
                        sb.Append('\\', runLen - 1);
                        i = runEnd + 5;
                        continue;
                    }

                    sb.Append('\\', runLen);
                    i = runEnd;
                    continue;
                }

                sb.Append(ch);
                i++;
            }

            return sb.ToString();
        }

        public static string BuildMessageKey(string platform, string chatId, string messageId) =>
            $"{StripNul(platform)}:{StripNul(chatId)}:{StripNul(messageId)}";

        public static string EncodeChatCursor(bool isPinned, long lastMsgMs, string chatKey)
        {
            string raw = $"{(isPinned ? 1 : 0)}:{lastMsgMs.ToString(CultureInfo.InvariantCulture)}:{chatKey}";
            return Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
        }

        public static bool TryDecodeChatCursor(string? cursor, out bool isPinned, out long lastMsgMs, out string chatKey)
        {
            isPinned = false;
            lastMsgMs = 0;
            chatKey = string.Empty;

            if (string.IsNullOrWhiteSpace(cursor))
            {
                return false;
            }

            try
            {
                string raw = Encoding.UTF8.GetString(Base64UrlDecode(cursor));
                string[] parts = raw.Split(':', 3);
                if (parts.Length != 3)
                {
                    return false;
                }

                if (parts[0] == "1")
                {
                    isPinned = true;
                }
                else if (parts[0] == "0")
                {
                    isPinned = false;
                }
                else
                {
                    return false;
                }

                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out lastMsgMs))
                {
                    return false;
                }

                chatKey = parts[2];
                return !string.IsNullOrEmpty(chatKey);
            }
            catch
            {
                return false;
            }
        }

        public static string EncodeMsgCursor(long tsMs, string msgId)
        {
            string raw = $"{tsMs.ToString(CultureInfo.InvariantCulture)}:{msgId}";
            return Base64UrlEncode(Encoding.UTF8.GetBytes(raw));
        }

        public static bool TryDecodeMsgCursor(string? cursor, out long tsMs, out string msgId)
        {
            tsMs = 0;
            msgId = string.Empty;

            if (string.IsNullOrWhiteSpace(cursor))
            {
                return false;
            }

            try
            {
                string raw = Encoding.UTF8.GetString(Base64UrlDecode(cursor));
                string[] parts = raw.Split(':', 2);
                if (parts.Length != 2)
                {
                    return false;
                }

                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out tsMs))
                {
                    return false;
                }

                msgId = parts[1];
                return !string.IsNullOrEmpty(msgId);
            }
            catch
            {
                return false;
            }
        }

        public Task InitializeAsync(CancellationToken ct = default) =>
            HubSchemaInitializer.InitializeAsync(_dataSource, ct);

        public async Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(chat);
            string chatKey = BuildChatKey(chat.Platform, chat.ChatId);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            const string sql = """
                INSERT INTO hub_chats (
                    chat_key, platform, chat_id, chat_type, title, avatar_url,
                    last_message_id, last_message_preview, last_message_ms,
                    unread_count, is_pinned, is_muted, updated_at_ms
                )
                VALUES (
                    @chat_key, @platform, @chat_id, @chat_type, @title, @avatar_url,
                    @last_message_id, @last_message_preview, @last_message_ms,
                    @unread_count, @is_pinned, @is_muted, @updated_at_ms
                )
                ON CONFLICT (chat_key) DO UPDATE SET
                    chat_type = COALESCE(NULLIF(EXCLUDED.chat_type, ''), hub_chats.chat_type),
                    title = COALESCE(NULLIF(EXCLUDED.title, ''), hub_chats.title),
                    avatar_url = COALESCE(NULLIF(EXCLUDED.avatar_url, ''), hub_chats.avatar_url),
                    last_message_id = CASE
                        WHEN EXCLUDED.last_message_ms >= hub_chats.last_message_ms AND EXCLUDED.last_message_id <> '' THEN EXCLUDED.last_message_id
                        ELSE hub_chats.last_message_id
                    END,
                    last_message_preview = CASE
                        WHEN EXCLUDED.last_message_ms >= hub_chats.last_message_ms AND EXCLUDED.last_message_preview <> '' THEN EXCLUDED.last_message_preview
                        ELSE hub_chats.last_message_preview
                    END,
                    last_message_ms = GREATEST(hub_chats.last_message_ms, EXCLUDED.last_message_ms),
                    unread_count = GREATEST(hub_chats.unread_count, EXCLUDED.unread_count),
                    is_pinned = EXCLUDED.is_pinned,
                    is_muted = EXCLUDED.is_muted,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("chat_key", StripNul(chatKey));
            cmd.Parameters.AddWithValue("platform", StripNul(chat.Platform));
            cmd.Parameters.AddWithValue("chat_id", StripNul(chat.ChatId));
            cmd.Parameters.AddWithValue("chat_type", StripNul(chat.ChatType));
            cmd.Parameters.AddWithValue("title", StripNul(chat.Title));
            cmd.Parameters.AddWithValue("avatar_url", StripNul(chat.AvatarUrl));
            cmd.Parameters.AddWithValue("last_message_id", StripNul(chat.LastMessageId));
            cmd.Parameters.AddWithValue("last_message_preview", StripNul(chat.LastMessagePreview));
            cmd.Parameters.AddWithValue("last_message_ms", chat.LastMessageTime);
            cmd.Parameters.AddWithValue("unread_count", chat.UnreadCount);
            cmd.Parameters.AddWithValue("is_pinned", chat.IsPinned);
            cmd.Parameters.AddWithValue("is_muted", chat.IsMuted);
            cmd.Parameters.AddWithValue("updated_at_ms", nowMs);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<HubPageResult<HubChatDto>> ListChatsAsync(
            string? platform,
            string? cursor,
            int limit,
            CancellationToken ct = default)
        {
            int effectiveLimit = Math.Clamp(limit, 1, 200);
            bool filterPlatform = !string.IsNullOrWhiteSpace(platform) &&
                                  !string.Equals(platform, HubPlatforms.All, StringComparison.OrdinalIgnoreCase);
            bool hasCursor = TryDecodeChatCursor(cursor, out bool cursorPinned, out long cursorMs, out string cursorKey);

            // Directory avatars for WhatsApp are uploaded asynchronously after the first
            // chat.updated event. Prefer the latest directory avatar so a refreshed avatar
            // is returned by chats.list even before another message arrives for the chat.
            var sb = new StringBuilder("""
                SELECT c.chat_key, c.platform, c.chat_id, c.chat_type, c.title,
                       COALESCE(
                           (SELECT NULLIF(ct.avatar_url, '') FROM hub_contacts ct
                             WHERE ct.platform = c.platform AND ct.user_id = c.chat_id
                             ORDER BY ct.updated_at_ms DESC LIMIT 1),
                           (SELECT NULLIF(g.avatar_url, '') FROM hub_groups g
                             WHERE g.platform = c.platform AND g.group_id = c.chat_id
                             ORDER BY g.updated_at_ms DESC LIMIT 1),
                           NULLIF(c.avatar_url, ''),
                           ''
                       ) AS avatar_url,
                       c.last_message_id, c.last_message_preview, c.last_message_ms,
                       c.unread_count, c.is_pinned, c.is_muted
                FROM hub_chats c
                WHERE 1=1
                """);

            if (filterPlatform)
            {
                sb.Append(" AND c.platform = @platform");
            }

            if (hasCursor)
            {
                sb.Append(" AND (c.is_pinned, c.last_message_ms, c.chat_key) < (@c_pinned, @c_ms, @c_key)");
            }

            sb.Append(" ORDER BY c.is_pinned DESC, c.last_message_ms DESC, c.chat_key DESC LIMIT @limit;");

            await using var cmd = _dataSource.CreateCommand(sb.ToString());
            if (filterPlatform)
            {
                cmd.Parameters.AddWithValue("platform", platform!);
            }

            if (hasCursor)
            {
                cmd.Parameters.AddWithValue("c_pinned", cursorPinned);
                cmd.Parameters.AddWithValue("c_ms", cursorMs);
                cmd.Parameters.AddWithValue("c_key", cursorKey);
            }

            cmd.Parameters.AddWithValue("limit", effectiveLimit + 1);

            var items = new List<HubChatDto>(effectiveLimit);
            string? lastKey = null;

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (items.Count == effectiveLimit)
                {
                    var last = items[^1];
                    return new HubPageResult<HubChatDto>
                    {
                        Items = items,
                        HasMore = true,
                        NextCursor = EncodeChatCursor(last.IsPinned, last.LastMessageTime, lastKey!)
                    };
                }

                lastKey = reader.GetString(0);
                items.Add(new HubChatDto
                {
                    Platform = reader.GetString(1),
                    ChatId = reader.GetString(2),
                    ChatType = reader.GetString(3),
                    Title = reader.GetString(4),
                    AvatarUrl = reader.GetString(5),
                    LastMessageId = reader.GetString(6),
                    LastMessagePreview = reader.GetString(7),
                    LastMessageTime = reader.GetInt64(8),
                    UnreadCount = reader.GetInt32(9),
                    IsPinned = reader.GetBoolean(10),
                    IsMuted = reader.GetBoolean(11)
                });
            }

            return new HubPageResult<HubChatDto>
            {
                Items = items,
                HasMore = false,
                NextCursor = null
            };
        }

        public async Task<bool> SetChatFlagsAsync(
            string platform,
            string chatId,
            bool? isPinned,
            bool? isMuted,
            CancellationToken ct = default)
        {
            string chatKey = BuildChatKey(platform, chatId);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            const string sql = """
                UPDATE hub_chats
                SET is_pinned = COALESCE(@is_pinned, is_pinned),
                    is_muted = COALESCE(@is_muted, is_muted),
                    updated_at_ms = @updated_at_ms
                WHERE chat_key = @chat_key;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("chat_key", chatKey);
            cmd.Parameters.AddWithValue("is_pinned", (object?)isPinned ?? DBNull.Value);
            cmd.Parameters.AddWithValue("is_muted", (object?)isMuted ?? DBNull.Value);
            cmd.Parameters.AddWithValue("updated_at_ms", nowMs);

            int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return affected > 0;
        }

        public async Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default)
        {
            string chatKey = BuildChatKey(platform, chatId);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            const string sql = """
                UPDATE hub_chats
                SET unread_count = 0,
                    updated_at_ms = @updated_at_ms
                WHERE chat_key = @chat_key;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("chat_key", chatKey);
            cmd.Parameters.AddWithValue("updated_at_ms", nowMs);

            int affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return affected > 0;
        }

        public async Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default)
        {
            string chatKey = BuildChatKey(platform, chatId);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            const string sql = """
                UPDATE hub_chats
                SET unread_count = unread_count + 1,
                    updated_at_ms = @updated_at_ms
                WHERE chat_key = @chat_key
                RETURNING unread_count;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("chat_key", chatKey);
            cmd.Parameters.AddWithValue("updated_at_ms", nowMs);

            object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is int count ? count : (result is long l ? (int)l : null);
        }

        public async Task<bool> ReplaceMessageIdAsync(
            string platform,
            string chatId,
            string oldMessageId,
            string newMessageId,
            long? newTimestamp = null,
            CancellationToken ct = default)
        {
            string oldKey = BuildMessageKey(platform, chatId, oldMessageId);
            string newKey = BuildMessageKey(platform, chatId, newMessageId);

            const string sql = """
                UPDATE hub_messages
                SET message_key = @new_key,
                    message_id = @new_message_id,
                    timestamp_ms = COALESCE(@new_timestamp, timestamp_ms)
                WHERE message_key = @old_key;
                """;

            await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("old_key", oldKey);
            cmd.Parameters.AddWithValue("new_key", newKey);
            cmd.Parameters.AddWithValue("new_message_id", StripNul(newMessageId));
            cmd.Parameters.AddWithValue("new_timestamp", (object?)newTimestamp ?? DBNull.Value);

            int rows = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return rows > 0;
        }

        public async Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(message);

            string chatKey = BuildChatKey(message.Platform, message.ChatId);
            string messageKey = BuildMessageKey(message.Platform, message.ChatId, message.MessageId);
            string segmentsJson = StripJsonNul(JsonConvert.SerializeObject(message.Segments ?? new List<HubSegmentDto>()));
            string previewText = StripNul(BuildPreviewText(message.Segments));

            const string sql = """
                INSERT INTO hub_messages (
                    message_key, chat_key, platform, chat_id, message_id,
                    sender_id, sender_name, sender_avatar_url, timestamp_ms,
                    reply_to_message_id, is_outgoing, is_recalled, segments, preview_text
                )
                VALUES (
                    @message_key, @chat_key, @platform, @chat_id, @message_id,
                    @sender_id, @sender_name, @sender_avatar_url, @timestamp_ms,
                    @reply_to_message_id, @is_outgoing, @is_recalled, @segments, @preview_text
                )
                ON CONFLICT (message_key) DO UPDATE SET
                    sender_name = EXCLUDED.sender_name,
                    sender_avatar_url = COALESCE(NULLIF(EXCLUDED.sender_avatar_url, ''), hub_messages.sender_avatar_url),
                    is_recalled = EXCLUDED.is_recalled,
                    segments = EXCLUDED.segments,
                    preview_text = EXCLUDED.preview_text
                RETURNING (xmax = 0) AS inserted;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("message_key", messageKey);
            cmd.Parameters.AddWithValue("chat_key", chatKey);
            cmd.Parameters.AddWithValue("platform", StripNul(message.Platform));
            cmd.Parameters.AddWithValue("chat_id", StripNul(message.ChatId));
            cmd.Parameters.AddWithValue("message_id", StripNul(message.MessageId));
            cmd.Parameters.AddWithValue("sender_id", StripNul(message.SenderId));
            cmd.Parameters.AddWithValue("sender_name", StripNul(message.SenderName));
            cmd.Parameters.AddWithValue("sender_avatar_url", StripNul(message.SenderAvatarUrl));
            cmd.Parameters.AddWithValue("timestamp_ms", message.Timestamp);
            cmd.Parameters.AddWithValue("reply_to_message_id", message.ReplyToMessageId == null ? DBNull.Value : (object)StripNul(message.ReplyToMessageId));
            cmd.Parameters.AddWithValue("is_outgoing", message.IsOutgoing);
            cmd.Parameters.AddWithValue("is_recalled", message.IsRecalled);
            cmd.Parameters.Add("segments", NpgsqlDbType.Jsonb).Value = segmentsJson;
            cmd.Parameters.AddWithValue("preview_text", previewText);

            object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            bool inserted = result is bool b && b;
            return new UpsertMessageOutcome(inserted, !inserted, message);
        }

        public async Task<HubPageResult<HubMessageDto>> ListMessagesAsync(
            string platform,
            string chatId,
            string? cursor,
            int limit,
            CancellationToken ct = default)
        {
            int effectiveLimit = Math.Clamp(limit, 1, 200);
            string chatKey = BuildChatKey(platform, chatId);
            bool hasCursor = TryDecodeMsgCursor(cursor, out long cursorTs, out string cursorMsgId);
            if (!string.IsNullOrWhiteSpace(cursor) && !hasCursor)
            {
                return new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = false,
                    NextCursor = null
                };
            }

            var sb = new StringBuilder("""
                SELECT platform, chat_id, message_id, sender_id, sender_name, sender_avatar_url,
                       timestamp_ms, reply_to_message_id, is_outgoing, is_recalled, segments
                FROM hub_messages
                WHERE chat_key = @chat_key
                """);

            if (hasCursor)
            {
                sb.Append(" AND (timestamp_ms, message_id) < (@c_ts, @c_mid)");
            }

            sb.Append(" ORDER BY timestamp_ms DESC, message_id DESC LIMIT @limit;");

            await using var cmd = _dataSource.CreateCommand(sb.ToString());
            cmd.Parameters.AddWithValue("chat_key", chatKey);
            if (hasCursor)
            {
                cmd.Parameters.AddWithValue("c_ts", cursorTs);
                cmd.Parameters.AddWithValue("c_mid", cursorMsgId);
            }

            cmd.Parameters.AddWithValue("limit", effectiveLimit + 1);

            return await ReadMessagePageAsync(cmd, effectiveLimit, ct).ConfigureAwait(false);
        }

        public async Task<HubPageResult<HubMessageDto>> SearchMessagesAsync(
            string? platform,
            string? chatId,
            string query,
            string? cursor,
            int limit,
            CancellationToken ct = default)
        {
            int effectiveLimit = Math.Clamp(limit, 1, 200);
            if (string.IsNullOrWhiteSpace(query))
            {
                return new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = false,
                    NextCursor = null
                };
            }

            bool filterPlatform = !string.IsNullOrWhiteSpace(platform) &&
                                  !string.Equals(platform, HubPlatforms.All, StringComparison.OrdinalIgnoreCase);
            bool filterChat = !string.IsNullOrWhiteSpace(chatId);
            bool hasCursor = TryDecodeMsgCursor(cursor, out long cursorTs, out string cursorMsgId);

            var sb = new StringBuilder("""
                SELECT platform, chat_id, message_id, sender_id, sender_name, sender_avatar_url,
                       timestamp_ms, reply_to_message_id, is_outgoing, is_recalled, segments
                FROM hub_messages
                WHERE preview_text ILIKE @pattern
                """);

            if (filterPlatform)
            {
                sb.Append(" AND platform = @platform");
            }

            if (filterChat)
            {
                sb.Append(" AND chat_id = @chat_id");
            }

            if (hasCursor)
            {
                sb.Append(" AND (timestamp_ms, message_id) < (@c_ts, @c_mid)");
            }

            sb.Append(" ORDER BY timestamp_ms DESC, message_id DESC LIMIT @limit;");

            await using var cmd = _dataSource.CreateCommand(sb.ToString());
            cmd.Parameters.AddWithValue("pattern", $"%{EscapeLike(query.Trim())}%");
            if (filterPlatform)
            {
                cmd.Parameters.AddWithValue("platform", platform!);
            }

            if (filterChat)
            {
                cmd.Parameters.AddWithValue("chat_id", chatId!);
            }

            if (hasCursor)
            {
                cmd.Parameters.AddWithValue("c_ts", cursorTs);
                cmd.Parameters.AddWithValue("c_mid", cursorMsgId);
            }

            cmd.Parameters.AddWithValue("limit", effectiveLimit + 1);

            return await ReadMessagePageAsync(cmd, effectiveLimit, ct).ConfigureAwait(false);
        }

        public async Task UpsertContactsAsync(
            string platform,
            IReadOnlyList<HubContactDto> contacts,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(contacts);
            if (contacts.Count == 0)
            {
                return;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const string sql = """
                INSERT INTO hub_contacts (contact_key, platform, user_id, display_name, remark, avatar_url, category_name, category_order, updated_at_ms)
                VALUES (@contact_key, @platform, @user_id, @display_name, @remark, @avatar_url, @category_name, @category_order, @updated_at_ms)
                ON CONFLICT (contact_key) DO UPDATE SET
                    display_name = EXCLUDED.display_name,
                    remark = EXCLUDED.remark,
                    avatar_url = COALESCE(NULLIF(EXCLUDED.avatar_url, ''), hub_contacts.avatar_url),
                    category_name = EXCLUDED.category_name,
                    category_order = EXCLUDED.category_order,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var c in contacts)
            {
                await using var cmd = new NpgsqlCommand(sql, conn, tx);
                string cleanPlatform = StripNul(platform);
                string cleanUserId = StripNul(c.UserId);
                cmd.Parameters.AddWithValue("contact_key", $"{cleanPlatform}:{cleanUserId}");
                cmd.Parameters.AddWithValue("platform", cleanPlatform);
                cmd.Parameters.AddWithValue("user_id", cleanUserId);
                cmd.Parameters.AddWithValue("display_name", StripNul(c.DisplayName));
                cmd.Parameters.AddWithValue("remark", StripNul(c.Remark));
                cmd.Parameters.AddWithValue("avatar_url", StripNul(c.AvatarUrl));
                cmd.Parameters.AddWithValue("category_name", StripNul(c.CategoryName));
                cmd.Parameters.AddWithValue("category_order", c.CategoryOrder);
                cmd.Parameters.AddWithValue("updated_at_ms", nowMs);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<HubContactDto>> ListContactsAsync(string? platform, CancellationToken ct = default)
        {
            bool filterPlatform = !string.IsNullOrWhiteSpace(platform) &&
                                  !string.Equals(platform, HubPlatforms.All, StringComparison.OrdinalIgnoreCase);

            string sql = filterPlatform
                ? """
                  SELECT ct.platform, ct.user_id, ct.display_name, ct.remark,
                         COALESCE(
                             NULLIF(ct.avatar_url, ''),
                             (SELECT NULLIF(c.avatar_url, '') FROM hub_chats c
                               WHERE c.platform = ct.platform AND c.chat_id = ct.user_id
                               ORDER BY c.last_message_ms DESC LIMIT 1),
                             ''
                         ) AS avatar_url,
                         ct.category_name, ct.category_order
                  FROM hub_contacts ct
                  WHERE ct.platform = @platform
                  ORDER BY ct.category_order, ct.category_name, ct.display_name, ct.user_id;
                  """
                : """
                  SELECT ct.platform, ct.user_id, ct.display_name, ct.remark,
                         COALESCE(
                             NULLIF(ct.avatar_url, ''),
                             (SELECT NULLIF(c.avatar_url, '') FROM hub_chats c
                               WHERE c.platform = ct.platform AND c.chat_id = ct.user_id
                               ORDER BY c.last_message_ms DESC LIMIT 1),
                             ''
                         ) AS avatar_url,
                         ct.category_name, ct.category_order
                  FROM hub_contacts ct
                  ORDER BY ct.platform, ct.category_order, ct.category_name, ct.display_name, ct.user_id;
                  """;

            await using var cmd = _dataSource.CreateCommand(sql);
            if (filterPlatform)
            {
                cmd.Parameters.AddWithValue("platform", platform!);
            }

            var list = new List<HubContactDto>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new HubContactDto
                {
                    Platform = reader.GetString(0),
                    UserId = reader.GetString(1),
                    DisplayName = reader.GetString(2),
                    Remark = reader.GetString(3),
                    AvatarUrl = reader.GetString(4),
                    CategoryName = reader.GetString(5),
                    CategoryOrder = reader.GetInt32(6)
                });
            }

            return list;
        }

        public async Task UpsertGroupsAsync(
            string platform,
            IReadOnlyList<HubGroupDto> groups,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(groups);
            if (groups.Count == 0)
            {
                return;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const string sql = """
                INSERT INTO hub_groups (group_key, platform, group_id, name, avatar_url, member_count, updated_at_ms)
                VALUES (@group_key, @platform, @group_id, @name, @avatar_url, @member_count, @updated_at_ms)
                ON CONFLICT (group_key) DO UPDATE SET
                    name = EXCLUDED.name,
                    avatar_url = COALESCE(NULLIF(EXCLUDED.avatar_url, ''), hub_groups.avatar_url),
                    member_count = EXCLUDED.member_count,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var g in groups)
            {
                await using var cmd = new NpgsqlCommand(sql, conn, tx);
                string cleanPlatform = StripNul(platform);
                string cleanGroupId = StripNul(g.GroupId);
                cmd.Parameters.AddWithValue("group_key", $"{cleanPlatform}:{cleanGroupId}");
                cmd.Parameters.AddWithValue("platform", cleanPlatform);
                cmd.Parameters.AddWithValue("group_id", cleanGroupId);
                cmd.Parameters.AddWithValue("name", StripNul(g.Name));
                cmd.Parameters.AddWithValue("avatar_url", StripNul(g.AvatarUrl));
                cmd.Parameters.AddWithValue("member_count", g.MemberCount);
                cmd.Parameters.AddWithValue("updated_at_ms", nowMs);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<HubGroupDto>> ListGroupsAsync(string? platform, CancellationToken ct = default)
        {
            bool filterPlatform = !string.IsNullOrWhiteSpace(platform) &&
                                  !string.Equals(platform, HubPlatforms.All, StringComparison.OrdinalIgnoreCase);

            string sql = filterPlatform
                ? """
                  SELECT g.platform, g.group_id, g.name,
                         COALESCE(
                             NULLIF(g.avatar_url, ''),
                             (SELECT NULLIF(c.avatar_url, '') FROM hub_chats c
                               WHERE c.platform = g.platform AND c.chat_id = g.group_id
                               ORDER BY c.last_message_ms DESC LIMIT 1),
                             ''
                         ) AS avatar_url,
                         g.member_count
                  FROM hub_groups g
                  WHERE g.platform = @platform
                  ORDER BY g.name, g.group_id;
                  """
                : """
                  SELECT g.platform, g.group_id, g.name,
                         COALESCE(
                             NULLIF(g.avatar_url, ''),
                             (SELECT NULLIF(c.avatar_url, '') FROM hub_chats c
                               WHERE c.platform = g.platform AND c.chat_id = g.group_id
                               ORDER BY c.last_message_ms DESC LIMIT 1),
                             ''
                         ) AS avatar_url,
                         g.member_count
                  FROM hub_groups g
                  ORDER BY g.platform, g.name, g.group_id;
                  """;

            await using var cmd = _dataSource.CreateCommand(sql);
            if (filterPlatform)
            {
                cmd.Parameters.AddWithValue("platform", platform!);
            }

            var list = new List<HubGroupDto>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new HubGroupDto
                {
                    Platform = reader.GetString(0),
                    GroupId = reader.GetString(1),
                    Name = reader.GetString(2),
                    AvatarUrl = reader.GetString(3),
                    MemberCount = reader.GetInt32(4)
                });
            }

            return list;
        }

        public async Task SaveAdapterConfigAsync(AdapterConfigRecord config, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(config);
            const string sql = """
                INSERT INTO hub_adapters (platform, enabled, config_json_encrypted, updated_at_ms)
                VALUES (@platform, @enabled, @config_json_encrypted, @updated_at_ms)
                ON CONFLICT (platform) DO UPDATE SET
                    enabled = EXCLUDED.enabled,
                    config_json_encrypted = EXCLUDED.config_json_encrypted,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("platform", config.Platform);
            cmd.Parameters.AddWithValue("enabled", config.Enabled);
            cmd.Parameters.AddWithValue("config_json_encrypted", config.ConfigJsonEncrypted);
            cmd.Parameters.AddWithValue("updated_at_ms", config.UpdatedAtMs);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<AdapterConfigRecord>> GetAdapterConfigsAsync(CancellationToken ct = default)
        {
            const string sql = "SELECT platform, enabled, config_json_encrypted, updated_at_ms FROM hub_adapters ORDER BY platform;";
            await using var cmd = _dataSource.CreateCommand(sql);
            var list = new List<AdapterConfigRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new AdapterConfigRecord(
                    reader.GetString(0),
                    reader.GetBoolean(1),
                    reader.GetString(2),
                    reader.GetInt64(3)));
            }

            return list;
        }

        public async Task<bool> DeleteAdapterConfigAsync(string platform, CancellationToken ct = default)
        {
            const string sql = "DELETE FROM hub_adapters WHERE platform = @platform;";
            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("platform", platform);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }

        public async Task<AdminAuthRecord?> GetAdminAuthAsync(CancellationToken ct = default)
        {
            const string sql = "SELECT password_hash, salt, updated_at_ms FROM hub_admin_auth WHERE id = 1;";
            await using var cmd = _dataSource.CreateCommand(sql);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return new AdminAuthRecord(reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
            }

            return null;
        }

        public async Task SaveAdminAuthAsync(AdminAuthRecord auth, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(auth);
            const string sql = """
                INSERT INTO hub_admin_auth (id, password_hash, salt, updated_at_ms)
                VALUES (1, @password_hash, @salt, @updated_at_ms)
                ON CONFLICT (id) DO UPDATE SET
                    password_hash = EXCLUDED.password_hash,
                    salt = EXCLUDED.salt,
                    updated_at_ms = EXCLUDED.updated_at_ms;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("password_hash", auth.PasswordHash);
            cmd.Parameters.AddWithValue("salt", auth.Salt);
            cmd.Parameters.AddWithValue("updated_at_ms", auth.UpdatedAtMs);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task SavePasskeyAsync(PasskeyRecord passkey, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(passkey);
            const string sql = """
                INSERT INTO hub_passkeys (credential_id, user_handle, public_key, sign_count, device_name, created_at_ms)
                VALUES (@credential_id, @user_handle, @public_key, @sign_count, @device_name, @created_at_ms)
                ON CONFLICT (credential_id) DO UPDATE SET
                    public_key = EXCLUDED.public_key,
                    sign_count = EXCLUDED.sign_count,
                    device_name = EXCLUDED.device_name;
                """;

            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("credential_id", passkey.CredentialId);
            cmd.Parameters.AddWithValue("user_handle", passkey.UserHandle);
            cmd.Parameters.AddWithValue("public_key", passkey.PublicKey);
            cmd.Parameters.AddWithValue("sign_count", (long)passkey.SignCount);
            cmd.Parameters.AddWithValue("device_name", passkey.DeviceName);
            cmd.Parameters.AddWithValue("created_at_ms", passkey.CreatedAtMs);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<PasskeyRecord>> ListPasskeysAsync(CancellationToken ct = default)
        {
            const string sql = "SELECT credential_id, user_handle, public_key, sign_count, device_name, created_at_ms FROM hub_passkeys ORDER BY created_at_ms DESC;";
            await using var cmd = _dataSource.CreateCommand(sql);
            var list = new List<PasskeyRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new PasskeyRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    (byte[])reader[2],
                    (uint)reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetInt64(5)));
            }

            return list;
        }

        public async Task<bool> UpdatePasskeySignCountAsync(string credentialId, uint signCount, CancellationToken ct = default)
        {
            const string sql = "UPDATE hub_passkeys SET sign_count = @sign_count WHERE credential_id = @credential_id;";
            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("credential_id", credentialId);
            cmd.Parameters.AddWithValue("sign_count", (long)signCount);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }

        public async Task<bool> DeletePasskeyAsync(string credentialId, CancellationToken ct = default)
        {
            const string sql = "DELETE FROM hub_passkeys WHERE credential_id = @credential_id;";
            await using var cmd = _dataSource.CreateCommand(sql);
            cmd.Parameters.AddWithValue("credential_id", credentialId);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }

        private static async Task<HubPageResult<HubMessageDto>> ReadMessagePageAsync(
            NpgsqlCommand cmd,
            int effectiveLimit,
            CancellationToken ct)
        {
            var items = new List<HubMessageDto>(effectiveLimit);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (items.Count == effectiveLimit)
                {
                    var last = items[^1];
                    return new HubPageResult<HubMessageDto>
                    {
                        Items = items,
                        HasMore = true,
                        NextCursor = EncodeMsgCursor(last.Timestamp, last.MessageId)
                    };
                }

                string segmentsJson = reader.GetString(10);
                var segments = JsonConvert.DeserializeObject<List<HubSegmentDto>>(segmentsJson) ?? new List<HubSegmentDto>();

                items.Add(new HubMessageDto
                {
                    Platform = reader.GetString(0),
                    ChatId = reader.GetString(1),
                    MessageId = reader.GetString(2),
                    SenderId = reader.GetString(3),
                    SenderName = reader.GetString(4),
                    SenderAvatarUrl = reader.GetString(5),
                    Timestamp = reader.GetInt64(6),
                    ReplyToMessageId = reader.IsDBNull(7) ? null : reader.GetString(7),
                    IsOutgoing = reader.GetBoolean(8),
                    IsRecalled = reader.GetBoolean(9),
                    Segments = segments
                });
            }

            return new HubPageResult<HubMessageDto>
            {
                Items = items,
                HasMore = false,
                NextCursor = null
            };
        }

        private static string BuildPreviewText(List<HubSegmentDto>? segments)
        {
            if (segments == null || segments.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                string? piece = null;
                if (!string.IsNullOrEmpty(seg.Text))
                {
                    piece = seg.Text;
                }
                else
                {
                    piece = (seg.Type ?? string.Empty).ToLowerInvariant() switch
                    {
                        "image" => "[图片]",
                        "video" => "[视频]",
                        "audio" => "[语音]",
                        "face" => "[表情]",
                        "forward" => "[聊天记录]",
                        "file" => !string.IsNullOrEmpty(seg.FileName) ? $"[文件]{seg.FileName}" : "[文件]",
                        _ => !string.IsNullOrEmpty(seg.FileName) ? seg.FileName : null
                    };
                }

                if (!string.IsNullOrEmpty(piece))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(piece);
                }
            }

            return sb.ToString();
        }

        private static string EscapeLike(string value) =>
            value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        private static string Base64UrlEncode(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] Base64UrlDecode(string value)
        {
            string padded = value.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod == 2) padded += "==";
            else if (mod == 3) padded += "=";
            return Convert.FromBase64String(padded);
        }
    }
}
