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
                    ["text"] = "Hello Teams!",
                    ["client_msg_id"] = "cid-10min"
                }
            });

            Assert.True(sendResp.Ok);
            var pageBefore = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:19:abc@unq.gbl.spaces", null, 50);
            Assert.Single(pageBefore.Items);
            Assert.Equal("teams:outbox:temp-1", pageBefore.Items[0].MessageId);

            // Simulate delayed self-echo 5 minutes (300,000 ms) later with matching client_msg_id
            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Teams,
                Event = "message.created",
                Timestamp = t0 + 300_000,
                Data = JToken.FromObject(new
                {
                    platform = HubPlatforms.Teams,
                    chat_id = "teams:19:abc@unq.gbl.spaces",
                    message_id = "teams:real-msg-999",
                    client_msg_id = "cid-10min",
                    sender_id = "teams:self",
                    sender_name = "Me",
                    timestamp = t0 + 300_000,
                    is_outgoing = true,
                    segments = new[] { new { type = "text", text = "Hello Teams!" } }
                })
            });

            var pageAfter = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:19:abc@unq.gbl.spaces", null, 50);
            Assert.Single(pageAfter.Items);
            Assert.Equal("teams:real-msg-999", pageAfter.Items[0].MessageId);
        }

        [Fact]
        public async Task DuplicateTextEcho_Within30sMatches_Outside30sDoesNotCollide()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter();
            router.RegisterAdapter(adapter);

            long t0 = 1_700_000_000_000;
            adapter.NextSentMessage = new HubMessageDto
            {
                Platform = HubPlatforms.Teams,
                ChatId = "teams:chat-win",
                MessageId = "teams:tmp-1",
                SenderId = "teams:self",
                SenderName = "Me",
                Timestamp = t0,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "ping" } }
            };

            await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "r1",
                Action = "messages.send",
                Platform = HubPlatforms.Teams,
                Params = new JObject { ["chat_id"] = "teams:chat-win", ["text"] = "ping" }
            });

            // 60s later (> 30s text window), without client_msg_id -> should NOT collapse
            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Teams,
                Event = "message.created",
                Timestamp = t0 + 60_000,
                Data = JToken.FromObject(new HubMessageDto
                {
                    Platform = HubPlatforms.Teams,
                    ChatId = "teams:chat-win",
                    MessageId = "teams:real-late",
                    SenderId = "teams:self",
                    SenderName = "Me",
                    Timestamp = t0 + 60_000,
                    IsOutgoing = true,
                    Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "ping" } }
                })
            });

            var pageLate = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:chat-win", null, 50);
            Assert.Equal(2, pageLate.Items.Count);

            // Send another "ping" and echo within 10s -> SHOULD collapse
            adapter.NextSentMessage = new HubMessageDto
            {
                Platform = HubPlatforms.Teams,
                ChatId = "teams:chat-win",
                MessageId = "teams:tmp-2",
                SenderId = "teams:self",
                SenderName = "Me",
                Timestamp = t0 + 100_000,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "ping" } }
            };
            await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "r2",
                Action = "messages.send",
                Platform = HubPlatforms.Teams,
                Params = new JObject { ["chat_id"] = "teams:chat-win", ["text"] = "ping" }
            });

            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Teams,
                Event = "message.created",
                Timestamp = t0 + 110_000,
                Data = JToken.FromObject(new HubMessageDto
                {
                    Platform = HubPlatforms.Teams,
                    ChatId = "teams:chat-win",
                    MessageId = "teams:real-fast",
                    SenderId = "teams:self",
                    SenderName = "Me",
                    Timestamp = t0 + 110_000,
                    IsOutgoing = true,
                    Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "ping" } }
                })
            });

            var pageFast = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:chat-win", null, 50);
            Assert.Equal(3, pageFast.Items.Count);
            Assert.Contains(pageFast.Items, m => m.MessageId == "teams:real-fast");
            Assert.DoesNotContain(pageFast.Items, m => m.MessageId == "teams:tmp-2");
        }

        [Fact]
        public async Task EmptyTextEcho_DoesNotCollideOnTextMatch()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter();
            router.RegisterAdapter(adapter);

            long t0 = 1_700_000_000_000;
            adapter.NextSentMessage = new HubMessageDto
            {
                Platform = HubPlatforms.Teams,
                ChatId = "teams:chat-img",
                MessageId = "teams:img-tmp-1",
                SenderId = "teams:self",
                SenderName = "Me",
                Timestamp = t0,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new() { Type = "image", Url = "https://example.com/a.png" } }
            };

            await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "r-img",
                Action = "messages.send",
                Platform = HubPlatforms.Teams,
                Params = new JObject
                {
                    ["chat_id"] = "teams:chat-img",
                    ["segments"] = new JArray { new JObject { ["type"] = "image", ["url"] = "https://example.com/a.png" } }
                }
            });

            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Teams,
                Event = "message.created",
                Timestamp = t0 + 1_000,
                Data = JToken.FromObject(new HubMessageDto
                {
                    Platform = HubPlatforms.Teams,
                    ChatId = "teams:chat-img",
                    MessageId = "teams:img-other-2",
                    SenderId = "teams:self",
                    SenderName = "Me",
                    Timestamp = t0 + 1_000,
                    IsOutgoing = true,
                    Segments = new List<HubSegmentDto> { new() { Type = "image", Url = "https://example.com/b.png" } }
                })
            });

            var page = await repo.ListMessagesAsync(HubPlatforms.Teams, "teams:chat-img", null, 50);
            Assert.Equal(2, page.Items.Count);
        }

        [Fact]
        public async Task MessageUpdated_UpsertsAndBroadcastsEvenWhenAlreadyStored()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var broadcasted = new List<HubEvent>();
            router.RegisterClient((evt, _) =>
            {
                broadcasted.Add(evt);
                return Task.CompletedTask;
            });

            var original = new HubMessageDto
            {
                Platform = HubPlatforms.Telegram,
                ChatId = "telegram:user:42",
                MessageId = "telegram:100",
                SenderId = "telegram:user:42",
                SenderName = "Alice",
                Timestamp = 1_700_000_000_000,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "before" } }
            };
            await repo.UpsertMessageAsync(original);

            var edited = new HubMessageDto
            {
                Platform = HubPlatforms.Telegram,
                ChatId = "telegram:user:42",
                MessageId = "telegram:100",
                SenderId = "telegram:user:42",
                SenderName = "Alice",
                Timestamp = 1_700_000_001_000,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "after edit" } }
            };

            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Telegram,
                Event = "message.updated",
                Timestamp = 1_700_000_001_000,
                Data = JToken.FromObject(edited)
            });

            var page = await repo.ListMessagesAsync(HubPlatforms.Telegram, "telegram:user:42", null, 10);
            Assert.Single(page.Items);
            Assert.Equal("after edit", page.Items[0].Segments[0].Text);

            var evt = Assert.Single(broadcasted);
            Assert.Equal("message.updated", evt.Event);
            Assert.Equal("after edit", evt.Data?["segments"]?[0]?["text"]?.Value<string>());
        }

        [Fact]
        public async Task ResolvePlatform_DynamicallyMatchesRegisteredTelegramAdapter()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var tg = new FakePlatformAdapter(HubPlatforms.Telegram);
            router.RegisterAdapter(tg);

            var resp = await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "tg-1",
                Action = "messages.history",
                Platform = HubPlatforms.All,
                Params = new JObject { ["chat_id"] = "telegram:123456", ["limit"] = 10 }
            });

            Assert.True(resp.Ok);

            var disconnected = new TaskCompletionSource<HubEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            router.RegisterClient((evt, _) =>
            {
                if (evt.Event == "platform.status" && evt.Platform == HubPlatforms.Telegram)
                {
                    disconnected.TrySetResult(evt);
                }
                return Task.CompletedTask;
            });

            Assert.True(router.UnregisterAdapter(HubPlatforms.Telegram));
            var statusEvt = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(statusEvt.Data?["connected"]?.Value<bool>() ?? true);
        }

        [Fact]
        public async Task History_RemoteIncompleteState_SurvivesLocalRequery()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter
            {
                HistoryHandler = (_, _, _) => new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto> { Message("teams:remote-1", 100) },
                    HasMore = true,
                    NextCursor = "seq:42",
                    Complete = true,
                    Retryable = false
                }
            };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(HistoryRequest("teams:chat-1", null, 50));

            Assert.True(resp.Ok);
            var page = resp.Data!.ToObject<HubPageResult<HubMessageDto>>()!;
            Assert.Single(page.Items);
            Assert.True(page.HasMore);
            Assert.Equal("seq:42", page.NextCursor);
            Assert.True(page.Complete);
            Assert.False(page.Retryable);
        }

        [Fact]
        public async Task History_RetryableEmptyRemote_KeepsCachedMessagesAndReportsRetry()
        {
            var repo = new InMemoryHubRepository();
            await repo.UpsertMessageAsync(Message("teams:cached-1", 50));
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter
            {
                HistoryHandler = (_, _, _) => new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = true,
                    Complete = false,
                    Retryable = true,
                    Error = "History sync is busy."
                }
            };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(HistoryRequest("teams:chat-1", null, 50));

            Assert.True(resp.Ok);
            var page = resp.Data!.ToObject<HubPageResult<HubMessageDto>>()!;
            Assert.Single(page.Items);
            Assert.Equal("teams:cached-1", page.Items[0].MessageId);
            Assert.False(page.Complete);
            Assert.True(page.Retryable);
            Assert.Equal("History sync is busy.", page.Error);
        }

        [Fact]
        public async Task History_RemoteException_KeepsCachedPageAndReportsRetry()
        {
            var repo = new InMemoryHubRepository();
            await repo.UpsertMessageAsync(Message("teams:cached-2", 50));
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter
            {
                HistoryHandler = (_, _, _) => throw new InvalidOperationException("sidecar offline")
            };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(HistoryRequest("teams:chat-1", null, 50));

            Assert.True(resp.Ok);
            var page = resp.Data!.ToObject<HubPageResult<HubMessageDto>>()!;
            Assert.Single(page.Items);
            Assert.Equal("teams:cached-2", page.Items[0].MessageId);
            Assert.False(page.Complete);
            Assert.True(page.Retryable);
            Assert.False(string.IsNullOrWhiteSpace(page.Error));
        }

        [Fact]
        public async Task History_AdapterCursorEmptyComplete_IsReturnedAsTerminal()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter
            {
                HistoryHandler = (_, cursor, _) =>
                {
                    Assert.Equal("seq:50", cursor);
                    return new HubPageResult<HubMessageDto>
                    {
                        Items = new List<HubMessageDto>(),
                        HasMore = false,
                        NextCursor = null,
                        Complete = true,
                        Retryable = false
                    };
                }
            };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(HistoryRequest("teams:chat-1", "seq:50", 50));

            Assert.True(resp.Ok);
            var page = resp.Data!.ToObject<HubPageResult<HubMessageDto>>()!;
            Assert.Empty(page.Items);
            Assert.False(page.HasMore);
            Assert.True(page.Complete);
            Assert.False(page.Retryable);
        }

        [Fact]
        public async Task MediaResolve_ForwardsResourceIdToAdapter()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter { ResolvedMediaUrl = "/media/media-7?token=abc" };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "media-1",
                Action = "media.resolve",
                Platform = HubPlatforms.Teams,
                Params = new JObject { ["resource_id"] = "teams-resource:7" }
            });

            Assert.True(resp.Ok);
            Assert.Equal("teams-resource:7", adapter.LastResolvedResourceId);
            Assert.Equal("/media/media-7?token=abc", resp.Data?["url"]?.ToString());
        }

        [Fact]
        public async Task FileResolve_FallsBackToMediaResolveForHistoryResource()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter { ResolvedMediaUrl = "/media/history-7?token=abc" };
            router.RegisterAdapter(adapter);

            var resp = await router.HandleClientRpcAsync(new HubRequest
            {
                Id = "file-1",
                Action = "file.resolve",
                Platform = HubPlatforms.Teams,
                Params = new JObject
                {
                    ["chat_id"] = "teams:chat-1",
                    ["file_id"] = "whatsapp-history:chat:msg"
                }
            });

            Assert.True(resp.Ok);
            Assert.Equal("whatsapp-history:chat:msg", adapter.LastResolvedResourceId);
            Assert.Equal("/media/history-7?token=abc", resp.Data?["url"]?.ToString());
        }

        private static HubRequest HistoryRequest(string chatId, string? cursor, int limit)
            => new HubRequest
            {
                Id = "history-" + Guid.NewGuid().ToString("N"),
                Action = "message.history",
                Platform = HubPlatforms.Teams,
                Params = new JObject { ["chat_id"] = chatId, ["cursor"] = cursor, ["limit"] = limit }
            };

        private static HubMessageDto Message(string id, long timestamp)
            => new HubMessageDto
            {
                Platform = HubPlatforms.Teams,
                ChatId = "teams:chat-1",
                MessageId = id,
                SenderId = "teams:self",
                SenderName = "Me",
                Timestamp = timestamp,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new() { Type = "text", Text = "cached" } }
            };

        [Fact]
        public async Task MarkRead_ResetsUnreadAndBroadcastsChatRead()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter(HubPlatforms.Qq);
            router.RegisterAdapter(adapter);

            var events = new List<HubEvent>();
            router.RegisterClient((e, _) => { events.Add(e); return Task.CompletedTask; });

            var req = new HubRequest
            {
                Id = "mr-1",
                Action = "chats.mark_read",
                Platform = HubPlatforms.Qq,
                Params = new JObject { ["chat_id"] = "qq:group:123" }
            };
            repo.UnreadCounts["qq:qq:group:123"] = 5;

            var resp = await router.HandleClientRpcAsync(req);
            Assert.True(resp.Ok);
            Assert.Equal(0, repo.UnreadCounts["qq:qq:group:123"]);
            var evt = Assert.Single(events, e => e.Event == "chat.read");
            Assert.Equal("qq:group:123", evt.Data?["chat_id"]?.Value<string>());
            Assert.Equal(0, evt.Data?["unread_count"]?.Value<int>());
        }

        [Fact]
        public async Task LiveIncomingMessage_IncrementsUnread_OutgoingAndHistoryDoNot()
        {
            var repo = new InMemoryHubRepository();
            var router = new HubRouterService(repo);
            var adapter = new FakePlatformAdapter(HubPlatforms.Qq);
            router.RegisterAdapter(adapter);
            router.RegisterClient((_, _) => Task.CompletedTask);

            var baseMsg = new HubMessageDto
            {
                Platform = HubPlatforms.Qq,
                ChatId = "qq:group:777",
                MessageId = "m1",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                IsOutgoing = false,
                Segments = new List<HubSegmentDto> { new HubSegmentDto { Type = "text", Text = "hi" } }
            };

            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Qq,
                Event = "message.created",
                Data = JObject.FromObject(baseMsg)
            });
            Assert.Equal(1, repo.UnreadCounts["qq:qq:group:777"]);

            var outMsg = new HubMessageDto
            {
                Platform = HubPlatforms.Qq,
                ChatId = "qq:group:777",
                MessageId = "m2",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                IsOutgoing = true,
                Segments = new List<HubSegmentDto> { new HubSegmentDto { Type = "text", Text = "self" } }
            };
            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Qq,
                Event = "message.created",
                Data = JObject.FromObject(outMsg)
            });
            Assert.Equal(1, repo.UnreadCounts["qq:qq:group:777"]);

            var histMsg = new HubMessageDto
            {
                Platform = HubPlatforms.Qq,
                ChatId = "qq:group:777",
                MessageId = "m3",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                IsOutgoing = false,
                Segments = new List<HubSegmentDto> { new HubSegmentDto { Type = "text", Text = "old" } }
            };
            await router.HandleAdapterEventAsync(new HubAdapterEvent
            {
                Platform = HubPlatforms.Qq,
                Event = "message.synced",
                Data = JObject.FromObject(histMsg)
            });
            Assert.Equal(1, repo.UnreadCounts["qq:qq:group:777"]);
        }

        private sealed class FakePlatformAdapter : IPlatformAdapter
        {
            public FakePlatformAdapter(string platform = HubPlatforms.Teams)
            {
                Platform = platform;
            }

            public string Platform { get; }
            public string DisplayName => $"Fake {Platform}";
            public string? SelfId => "teams:self";
            public string? SelfDisplayName => "Me";
            public HubCapabilities Capabilities { get; } = new();
            public AdapterStatus Status => AdapterStatus.Connected;
            public string? QrCodeData => null;
            public HubMessageDto? NextSentMessage { get; set; }
            public Func<string, string?, int, HubPageResult<HubMessageDto>>? HistoryHandler { get; set; }
            public string? ResolvedMediaUrl { get; set; }
            public string? LastResolvedResourceId { get; private set; }

            public event EventHandler<HubAdapterEvent>? EventReceived;
            public void RaiseEvent(HubAdapterEvent evt) => EventReceived?.Invoke(this, evt);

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
                => Task.FromResult(HistoryHandler?.Invoke(chatId, cursor, limit)
                    ?? new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() });

            public Task<string?> ResolveMediaUrlAsync(string resourceId, CancellationToken ct = default)
            {
                LastResolvedResourceId = resourceId;
                return Task.FromResult(ResolvedMediaUrl);
            }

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
            public Dictionary<string, int> UnreadCounts { get; } = new(StringComparer.Ordinal);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default)
            {
                UnreadCounts[$"{platform}:{chatId}"] = 0;
                return Task.FromResult(true);
            }
            public Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default)
            {
                string key = $"{platform}:{chatId}";
                int next = UnreadCounts.TryGetValue(key, out int cur) ? cur + 1 : 1;
                UnreadCounts[key] = next;
                return Task.FromResult<int?>(next);
            }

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
