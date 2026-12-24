using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace AnnaHub.Core.Storage
{
    public static class HubSchemaInitializer
    {
        private const string SchemaSql = """
            CREATE EXTENSION IF NOT EXISTS pg_trgm;

            CREATE TABLE IF NOT EXISTS hub_chats (
                chat_key TEXT PRIMARY KEY,
                platform TEXT NOT NULL,
                chat_id TEXT NOT NULL,
                chat_type TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT '',
                avatar_url TEXT NOT NULL DEFAULT '',
                last_message_id TEXT NOT NULL DEFAULT '',
                last_message_preview TEXT NOT NULL DEFAULT '',
                last_message_ms BIGINT NOT NULL DEFAULT 0,
                unread_count INT NOT NULL DEFAULT 0,
                is_pinned BOOLEAN NOT NULL DEFAULT FALSE,
                is_muted BOOLEAN NOT NULL DEFAULT FALSE,
                updated_at_ms BIGINT NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_hub_chats_sort
                ON hub_chats (is_pinned DESC, last_message_ms DESC, chat_key DESC);

            CREATE INDEX IF NOT EXISTS idx_hub_chats_platform_sort
                ON hub_chats (platform, is_pinned DESC, last_message_ms DESC, chat_key DESC);

            CREATE TABLE IF NOT EXISTS hub_messages (
                message_key TEXT PRIMARY KEY,
                chat_key TEXT NOT NULL,
                platform TEXT NOT NULL,
                chat_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                sender_id TEXT NOT NULL DEFAULT '',
                sender_name TEXT NOT NULL DEFAULT '',
                sender_avatar_url TEXT NOT NULL DEFAULT '',
                timestamp_ms BIGINT NOT NULL,
                reply_to_message_id TEXT,
                is_outgoing BOOLEAN NOT NULL DEFAULT FALSE,
                is_recalled BOOLEAN NOT NULL DEFAULT FALSE,
                segments JSONB NOT NULL DEFAULT '[]'::jsonb,
                preview_text TEXT NOT NULL DEFAULT ''
            );

            CREATE INDEX IF NOT EXISTS idx_hub_messages_chat_ts
                ON hub_messages (chat_key, timestamp_ms DESC, message_id DESC);

            CREATE INDEX IF NOT EXISTS idx_hub_messages_preview_trgm
                ON hub_messages USING GIN (preview_text gin_trgm_ops);

            CREATE TABLE IF NOT EXISTS hub_contacts (
                contact_key TEXT PRIMARY KEY,
                platform TEXT NOT NULL,
                user_id TEXT NOT NULL,
                display_name TEXT NOT NULL DEFAULT '',
                remark TEXT NOT NULL DEFAULT '',
                avatar_url TEXT NOT NULL DEFAULT '',
                category_name TEXT NOT NULL DEFAULT '',
                category_order INT NOT NULL DEFAULT 0,
                updated_at_ms BIGINT NOT NULL DEFAULT 0
            );

            ALTER TABLE hub_contacts ADD COLUMN IF NOT EXISTS category_name TEXT NOT NULL DEFAULT '';
            ALTER TABLE hub_contacts ADD COLUMN IF NOT EXISTS category_order INT NOT NULL DEFAULT 0;

            CREATE INDEX IF NOT EXISTS idx_hub_contacts_platform
                ON hub_contacts (platform, display_name);

            CREATE TABLE IF NOT EXISTS hub_groups (
                group_key TEXT PRIMARY KEY,
                platform TEXT NOT NULL,
                group_id TEXT NOT NULL,
                name TEXT NOT NULL DEFAULT '',
                avatar_url TEXT NOT NULL DEFAULT '',
                member_count INT NOT NULL DEFAULT 0,
                updated_at_ms BIGINT NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_hub_groups_platform
                ON hub_groups (platform, name);

            CREATE TABLE IF NOT EXISTS hub_adapters (
                platform TEXT PRIMARY KEY,
                enabled BOOLEAN NOT NULL DEFAULT FALSE,
                config_json_encrypted TEXT NOT NULL DEFAULT '',
                updated_at_ms BIGINT NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS hub_admin_auth (
                id INT PRIMARY KEY DEFAULT 1,
                password_hash TEXT NOT NULL,
                salt TEXT NOT NULL,
                updated_at_ms BIGINT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS hub_passkeys (
                credential_id TEXT PRIMARY KEY,
                user_handle TEXT NOT NULL,
                public_key BYTEA NOT NULL,
                sign_count BIGINT NOT NULL DEFAULT 0,
                device_name TEXT NOT NULL DEFAULT '',
                created_at_ms BIGINT NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS hub_push_subscriptions (
                endpoint TEXT PRIMARY KEY,
                p256dh TEXT NOT NULL,
                auth TEXT NOT NULL,
                user_agent TEXT NOT NULL DEFAULT '',
                mute_groups BOOLEAN NOT NULL DEFAULT FALSE,
                created_at_ms BIGINT NOT NULL DEFAULT 0,
                updated_at_ms BIGINT NOT NULL DEFAULT 0
            );

            ALTER TABLE hub_push_subscriptions ADD COLUMN IF NOT EXISTS mute_groups BOOLEAN NOT NULL DEFAULT FALSE;
            """;

        public static async Task InitializeAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(dataSource);

            await using var cmd = dataSource.CreateCommand(SchemaSql);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
