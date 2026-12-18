using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Storage;
using Npgsql;
using Xunit;

namespace AnnaHub.Tests
{
    public class StorageAndCursorTests
    {
        [Theory]
        [InlineData(true, 1734500000123L, "qq:123456")]
        [InlineData(false, 0L, "teams:19:abc:def@thread.v2")]
        [InlineData(true, -1L, "whatsapp:85299998888@s.whatsapp.net")]
        public void ChatCursor_RoundtripsLosslessly(bool isPinned, long lastMsgMs, string chatKey)
        {
            string encoded = PgHubRepository.EncodeChatCursor(isPinned, lastMsgMs, chatKey);
            bool ok = PgHubRepository.TryDecodeChatCursor(encoded, out bool decodedPinned, out long decodedMs, out string decodedKey);

            Assert.True(ok);
            Assert.Equal(isPinned, decodedPinned);
            Assert.Equal(lastMsgMs, decodedMs);
            Assert.Equal(chatKey, decodedKey);
        }

        [Theory]
        [InlineData(1734500000999L, "msg_001")]
        [InlineData(1734500000999L, "teams:msg:with:colons")]
        public void MsgCursor_RoundtripsLosslessly(long tsMs, string msgId)
        {
            string encoded = PgHubRepository.EncodeMsgCursor(tsMs, msgId);
            bool ok = PgHubRepository.TryDecodeMsgCursor(encoded, out long decodedTs, out string decodedMsgId);

            Assert.True(ok);
            Assert.Equal(tsMs, decodedTs);
            Assert.Equal(msgId, decodedMsgId);
        }

        [Fact]
        public void SecretBox_EncryptDecrypt_RoundtripAndTamperDetection()
        {
            var box = new SecretBox("test-master-secret-key");
            const string plaintext = "{\"token\":\"super-secret-123\",\"host\":\"127.0.0.1\"}";

            string cipher1 = box.Encrypt(plaintext);
            string cipher2 = box.Encrypt(plaintext);

            Assert.NotEqual(cipher1, cipher2);
            Assert.Equal(plaintext, box.Decrypt(cipher1));
            Assert.Equal(plaintext, box.Decrypt(cipher2));

            byte[] raw = Convert.FromBase64String(cipher1);
            raw[^1] ^= 0xFF;
            string tampered = Convert.ToBase64String(raw);

            Assert.ThrowsAny<CryptographicException>(() => box.Decrypt(tampered));
        }

        [Fact]
        public async Task PgHubRepository_LiveIntegration_WhenEnvVarSet()
        {
            string? connStr = Environment.GetEnvironmentVariable("ANNAHUB_TEST_PG");
            if (string.IsNullOrWhiteSpace(connStr))
            {
                return;
            }

            await using var dataSource = NpgsqlDataSource.Create(connStr);
            var repo = new PgHubRepository(dataSource);
            await repo.InitializeAsync();

            var chat = new HubChatDto
            {
                Platform = HubPlatforms.Qq,
                ChatId = "test-chat-1",
                ChatType = "private",
                Title = "Test Chat",
                LastMessageId = "m1",
                LastMessagePreview = "hello",
                LastMessageTime = 1734500000000,
                UnreadCount = 1,
                IsPinned = true
            };
            await repo.UpsertChatAsync(chat);

            var msg = new HubMessageDto
            {
                Platform = HubPlatforms.Qq,
                ChatId = "test-chat-1",
                MessageId = "m1",
                SenderId = "u1",
                SenderName = "Alice",
                Timestamp = 1734500000000,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "hello trigram search" } }
            };
            var outcome = await repo.UpsertMessageAsync(msg);
            Assert.True(outcome.Message.MessageId == "m1");

            var search = await repo.SearchMessagesAsync(HubPlatforms.Qq, "test-chat-1", "trigram", null, 10);
            Assert.Contains(search.Items, m => m.MessageId == "m1");
        }
    }
}
