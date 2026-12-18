using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Storage;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class HubRouterDedupTests
    {
        [Fact]
        public async Task DelayedSelfEchoWithin10Minutes_UpdatesOptimisticMessageInPlaceWithoutDuplicating()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter();
            router.RegisterAdapter(adapter);

            long t0 = 1_700_000_000_000;
            adapter.NextSentMessage = new HubMessageDto
            {
                Platform = HubPlatforms.Teams,
                ChatId = "teams:19:abc@unq.gbl.spaces",
                MessageId = "teams:outbox:temp-1",
                SenderId = "teams:self",
                SenderName = "Me",
                Timestamp = t0,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "Hello Teams!" } }
            };

            var sendResp = await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "req-1",
                Action = "messages.send",
                Platform = HubPlatforms.Teams,
                Params = new JObject
                {
                    ["chat_id"] = "teams:19:abc@unq.gbl.spaces",
                    ["text"] = "Hello Teams!"
                }
            });

            Assert.True(sendResp.Ok);
            var pageBefore = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:19:abc@unq.gbl.spaces", null, 50);
            Assert.Single(pageBefore.Items);
            Assert.Equal("teams:outbox:temp-1", pageBefore.Items[0].MessageId);

            // Simulate delayed self-echo 5 minutes (300,000 ms) later with real platform message ID
            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Teams,
                Event = "message.created",
                Timestamp = t0 + 300_000,
                Data = JToken.FromObject(new HubMessageDto
                {
                    Platform = HubPlatforms.Teams,
                    ChatId = "teams:19:abc@unq.gbl.spaces",
                    MessageId = "teams:real-msg-999",
                    SenderId = "teams:self",
                    SenderName = "Me",
                    Timestamp = t0 + 300_000,
                    IsOutgoing = true,
                    Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "Hello Teams!" } }
                })
            });

            var pageAfter = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:19:abc@unq.gbl.spaces", null, 50);
            Assert.Single(pageAfter.Items);
            Assert.Equal("teams:real-msg-999", pageAfter.Items[0].MessageId);
        }

        private sealed class FakePlatformAdapter : IPlatformAdapter
        {
            public string Platform => HubPlatforms.Teams;
            public string DisplayName => "Fake Teams";
            public string? SelfId => "teams:self";
            public string? SelfDisplayName => "Me";
            public HubCapabilities Capabilities { get; } = new();
            public AdapterStatus Status => AdapterStatus.Connected;
            public string? QrCodeData => null;
            public HubMessageDto? NextSentMessage { get; set; }

            public event EventHandler<HubAdapterEvent>? EventReceived;

            public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

            public Task<HubMessageDto> SendMessageAsync(
                string chatId,
                IReadOnlyList<HubSegmentDto> segments,
                string? replyToMessageId = null,
                string? clientMsgId = null,
                CancellationToken ct = default)
                => Task.FromResult(NextSentMessage!);

            public Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(string chatId, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() });

            public Task<AdapterMediaResult?> FetchMediaAsync(string mediaIdOrUrl, CancellationToken ct = default)
                => Task.FromResult<AdapterMediaResult?>(null);

            public Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default) => Task.FromResult(true);
            public Task SyncDirectoryAsync(CancellationToken ct = default) => Task.CompletedTask;
        }

        private sealed class InMemoryHubRepository : IHubRepository
        {
            private readonly List<HubMessageDto> _messages = new();

            public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default) => Task.CompletedTask;
            public Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubChatDto> { Items = new List<HubChatDto>() });
            public Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default)
                => Task.FromResult(true);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default)
                => Task.FromResult(true);

            public Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default)
            {
                int idx = _messages.FindIndex(m => m.Platform == message.Platform && m.ChatId == message.ChatId && m.MessageId == message.MessageId);
                if (idx >= 0)
                {
                    _messages[idx] = message;
                    return Task.FromResult(new UpsertMessageOutcome(false, true, message));
                }
                _messages.Add(message);
                return Task.FromResult(new UpsertMessageOutcome(true, false, message));
            }

            public Task<bool> ReplaceMessageIdAsync(string platform, string chatId, string oldMessageId, string newMessageId, long? newTimestamp = null, CancellationToken ct = default)
            {
                var msg = _messages.FirstOrDefault(m => m.Platform == platform && m.ChatId == chatId && m.MessageId == oldMessageId);
                if (msg == null) return Task.FromResult(false);
                msg.MessageId = newMessageId;
                if (newTimestamp.HasValue) msg.Timestamp = newTimestamp.Value;
                return Task.FromResult(true);
            }

            public Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string platform, string chatId, string? cursor, int limit, CancellationToken ct = default)
            {
                var items = _messages.Where(m => m.Platform == platform && m.ChatId == chatId).Take(limit).ToList();
                return Task.FromResult(new HubPageResult<HubMessageDto> { Items = items, HasMore = false });
            }

            public Task<HubPageResult<HubMessageDto>> SearchMessagesAsync(string? platform, string? chatId, string query, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() });

            public Task UpsertContactsAsync(string platform, IReadOnlyList<HubContactDto> contacts, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<HubContactDto>> ListContactsAsync(string? platform, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<HubContactDto>>(Array.Empty<HubContactDto>());
            public Task UpsertGroupsAsync(string platform, IReadOnlyList<HubGroupDto> groups, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<HubGroupDto>> ListGroupsAsync(string? platform, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<HubGroupDto>>(Array.Empty<HubGroupDto>());
            public Task SaveAdapterConfigAsync(AdapterConfigRecord config, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<AdapterConfigRecord>> GetAdapterConfigsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<AdapterConfigRecord>>(Array.Empty<AdapterConfigRecord>());
            public Task<bool> DeleteAdapterConfigAsync(string platform, CancellationToken ct = default) => Task.FromResult(true);
            public Task<AdminAuthRecord?> GetAdminAuthAsync(CancellationToken ct = default) => Task.FromResult<AdminAuthRecord?>(null);
            public Task SaveAdminAuthAsync(AdminAuthRecord auth, CancellationToken ct = default) => Task.CompletedTask;
            public Task SavePasskeyAsync(PasskeyRecord passkey, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<PasskeyRecord>> ListPasskeysAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<PasskeyRecord>>(Array.Empty<PasskeyRecord>());
            public Task<bool> UpdatePasskeySignCountAsync(string credentialId, uint signCount, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> DeletePasskeyAsync(string credentialId, CancellationToken ct = default) => Task.FromResult(true);
        }
    }
}
