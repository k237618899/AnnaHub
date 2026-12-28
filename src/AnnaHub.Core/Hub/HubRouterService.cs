using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Storage;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Hub
{
    public sealed class HubRouterService
    {
        public const long PendingEchoWindowMs = 600_000;
        public const long PendingTextEchoWindowMs = 30_000;

        private sealed record PendingOutgoingSend(
            string Platform,
            string ChatId,
            string NormalizedText,
            long TimestampMs,
            string OptimisticMessageId,
            string? ClientMsgId);

        private readonly IHubRepository _repository;
        private readonly ConcurrentDictionary<string, IPlatformAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Func<HubEvent, CancellationToken, Task>> _clients = new(StringComparer.Ordinal);
        private readonly List<PendingOutgoingSend> _pendingSends = new();
        private readonly object _pendingLock = new();

        public event Action<HubMessageDto>? IncomingMessagePersisted;

        public HubRouterService(IHubRepository repository)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        public void RegisterAdapter(IPlatformAdapter adapter)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            if (_adapters.TryGetValue(adapter.Platform, out var existing))
            {
                existing.EventReceived -= OnAdapterEventReceived;
            }

            _adapters[adapter.Platform] = adapter;
            adapter.EventReceived += OnAdapterEventReceived;
        }

        public bool UnregisterAdapter(string platform)
        {
            if (_adapters.TryRemove(platform, out var adapter))
            {
                adapter.EventReceived -= OnAdapterEventReceived;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await BroadcastEventAsync(new HubEvent
                        {
                            Event = "platform.status",
                            Platform = adapter.Platform,
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            Data = new JObject
                            {
                                ["platform"] = adapter.Platform,
                                ["connected"] = false,
                                ["status"] = "disconnected"
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[HubRouter] Failed broadcasting disconnect for '{adapter.Platform}': {ex}");
                    }
                });
                return true;
            }
            return false;
        }

        public IPlatformAdapter? GetAdapter(string platform)
            => _adapters.TryGetValue(platform, out var adapter) ? adapter : null;

        public IReadOnlyCollection<IPlatformAdapter> GetAdapters()
            => _adapters.Values.ToArray();

        public string RegisterClient(Func<HubEvent, CancellationToken, Task> sender)
        {
            string id = Guid.NewGuid().ToString("N");
            _clients[id] = sender;
            return id;
        }

        public void UnregisterClient(string clientId)
        {
            _clients.TryRemove(clientId, out _);
        }

        public async Task BroadcastEventAsync(HubEvent evt, CancellationToken ct = default)
        {
            var dead = new List<string>();
            foreach (var (clientId, sender) in _clients)
            {
                try
                {
                    await sender(evt, ct).ConfigureAwait(false);
                }
                catch
                {
                    dead.Add(clientId);
                }
            }

            foreach (var id in dead)
            {
                _clients.TryRemove(id, out _);
            }
        }

        public async Task<HubResponse> HandleClientRpcAsync(HubRequest req, CancellationToken ct = default)
        {
            if (req == null)
            {
                return ErrorResponse("", "Invalid request");
            }

            string id = req.Id ?? string.Empty;
            string action = req.Action ?? string.Empty;
            JObject p = req.Params ?? new JObject();

            try
            {
                return action switch
                {
                    "auth.info" => OkResponse(id, new JObject
                    {
                        ["authenticated"] = true,
                        ["server_time_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    }),

                    "platforms.list" or "hub.platforms" => OkResponse(id, JArray.FromObject(_adapters.Values.Select(a => new HubPlatformInfo
                    {
                        Platform = a.Platform,
                        DisplayName = a.DisplayName,
                        Connected = a.Status == AdapterStatus.Connected,
                        SelfId = a.SelfId ?? string.Empty,
                        SelfName = a.SelfDisplayName ?? string.Empty,
                        Capabilities = a.Capabilities
                    }))),

                    "chats.list" or "chat.list" => await HandleChatsListAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "chats.pin" or "chat.pin" => await HandleChatPinAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "chats.mute" or "chat.mute" => await HandleChatMuteAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "chats.mark_read" or "chat.mark_read" => await HandleChatMarkReadAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "contacts.list" or "contact.list" => await HandleContactsListAsync(id, req.Platform, ct).ConfigureAwait(false),
                    "groups.list" or "group.list" => await HandleGroupsListAsync(id, req.Platform, ct).ConfigureAwait(false),
                    "messages.history" or "message.history" => await HandleMessagesHistoryAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "messages.send" or "message.send" => await HandleMessagesSendAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "messages.recall" or "message.recall" => await HandleMessagesRecallAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "messages.search" or "message.search" => await HandleMessagesSearchAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "messages.get" or "message.get" => await HandleMessageGetAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "media.resolve" => await HandleMediaResolveAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "file.resolve" => await HandleFileResolveAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "forward.get" => await HandleForwardGetAsync(id, req.Platform, p, ct).ConfigureAwait(false),
                    "stickers.list" or "sticker.list" => await HandleStickersListAsync(id, req.Platform, p, ct).ConfigureAwait(false),

                    _ => ErrorResponse(id, $"Unknown action: {action}")
                };
            }
            catch (Exception ex)
            {
                return ErrorResponse(id, ex.Message);
            }
        }

        private async Task<HubResponse> HandleChatsListAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string? plat = string.IsNullOrWhiteSpace(platform) || platform == HubPlatforms.All ? null : platform;
            string? cursor = p.Value<string>("cursor");
            int limit = p.Value<int?>("limit") ?? 50;
            var page = await _repository.ListChatsAsync(plat, cursor, limit, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(cursor) && (page.Items == null || page.Items.Count == 0))
            {
                await TrySyncAdaptersAsync(plat, ct).ConfigureAwait(false);
                page = await _repository.ListChatsAsync(plat, cursor, limit, ct).ConfigureAwait(false);
            }
            return OkResponse(id, JToken.FromObject(page));
        }

        private async Task<HubResponse> HandleChatPinAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            bool isPinned = p.Value<bool?>("is_pinned") ?? true;
            bool ok = await _repository.SetChatFlagsAsync(plat, chatId, isPinned, null, ct).ConfigureAwait(false);
            return OkResponse(id, new JObject { ["updated"] = ok });
        }

        private async Task<HubResponse> HandleChatMuteAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            bool isMuted = p.Value<bool?>("is_muted") ?? true;
            bool ok = await _repository.SetChatFlagsAsync(plat, chatId, null, isMuted, ct).ConfigureAwait(false);
            return OkResponse(id, new JObject { ["updated"] = ok });
        }

        private async Task<HubResponse> HandleChatMarkReadAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            await _repository.MarkChatReadAsync(plat, chatId, ct).ConfigureAwait(false);

            if (_adapters.TryGetValue(plat, out var adapter))
            {
                await adapter.MarkReadAsync(chatId, ct).ConfigureAwait(false);
            }

            await BroadcastEventAsync(new HubEvent
            {
                Event = "chat.read",
                Platform = plat,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = new JObject
                {
                    ["platform"] = plat,
                    ["chat_id"] = chatId,
                    ["unread_count"] = 0
                }
            }, ct).ConfigureAwait(false);

            return OkResponse(id, new JObject { ["ok"] = true });
        }

        private async Task<HubResponse> HandleContactsListAsync(string id, string? platform, CancellationToken ct)
        {
            string? plat = string.IsNullOrWhiteSpace(platform) || platform == HubPlatforms.All ? null : platform;
            var contacts = await _repository.ListContactsAsync(plat, ct).ConfigureAwait(false);
            if (contacts.Count == 0)
            {
                await TrySyncAdaptersAsync(plat, ct).ConfigureAwait(false);
                contacts = await _repository.ListContactsAsync(plat, ct).ConfigureAwait(false);
            }
            return OkResponse(id, JArray.FromObject(contacts));
        }

        private async Task<HubResponse> HandleGroupsListAsync(string id, string? platform, CancellationToken ct)
        {
            string? plat = string.IsNullOrWhiteSpace(platform) || platform == HubPlatforms.All ? null : platform;
            var groups = await _repository.ListGroupsAsync(plat, ct).ConfigureAwait(false);
            if (groups.Count == 0)
            {
                await TrySyncAdaptersAsync(plat, ct).ConfigureAwait(false);
                groups = await _repository.ListGroupsAsync(plat, ct).ConfigureAwait(false);
            }
            return OkResponse(id, JArray.FromObject(groups));
        }

        private async Task TrySyncAdaptersAsync(string? platform, CancellationToken ct)
        {
            var targets = string.IsNullOrWhiteSpace(platform)
                ? _adapters.Values.ToArray()
                : (_adapters.TryGetValue(platform, out var a) ? new[] { a } : Array.Empty<IPlatformAdapter>());

            foreach (var adapter in targets)
            {
                if (adapter.Status != AdapterStatus.Connected) continue;
                try
                {
                    await adapter.SyncDirectoryAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // Do not fail the RPC if one adapter fails to sync
                }
            }
        }

        private async Task<HubResponse> HandleMessagesHistoryAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            string? cursor = p.Value<string>("cursor");
            int limit = p.Value<int?>("limit") ?? 50;

            bool isAdapterCursor = !string.IsNullOrWhiteSpace(cursor) &&
                (cursor.StartsWith("seq:", StringComparison.OrdinalIgnoreCase) ||
                 cursor.StartsWith("id:", StringComparison.OrdinalIgnoreCase) ||
                 cursor.StartsWith("tgid:", StringComparison.OrdinalIgnoreCase));

            HubPageResult<HubMessageDto> page;
            if (!isAdapterCursor)
            {
                page = await _repository.ListMessagesAsync(plat, chatId, cursor, limit, ct).ConfigureAwait(false);
            }
            else
            {
                page = new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = false,
                    NextCursor = null
                };
            }

            bool needRemote = isAdapterCursor || page.Items == null || page.Items.Count < limit;
            if (needRemote && _adapters.TryGetValue(plat, out var adapter))
            {
                try
                {
                    HubPageResult<HubMessageDto> remote;
                    if (adapter is IAnchoredHistoryAdapter anchored)
                    {
                        HubMessageDto? anchor = null;
                        if (page.Items != null && page.Items.Count > 0)
                        {
                            anchor = page.Items.OrderBy(m => m.Timestamp).FirstOrDefault();
                        }
                        else if (!string.IsNullOrWhiteSpace(cursor))
                        {
                            var allRecent = await _repository.ListMessagesAsync(plat, chatId, null, 200, ct).ConfigureAwait(false);
                            anchor = allRecent.Items?.OrderBy(m => m.Timestamp).FirstOrDefault();
                        }
                        remote = await anchored.FetchHistoryAsync(chatId, cursor, limit, anchor, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        remote = await adapter.FetchHistoryAsync(chatId, cursor, limit, ct).ConfigureAwait(false);
                    }

                    if (remote.Items != null && remote.Items.Count > 0)
                    {
                        foreach (var msg in remote.Items)
                        {
                            await _repository.UpsertMessageAsync(msg, ct).ConfigureAwait(false);
                        }
                        if (!isAdapterCursor)
                        {
                            page = await _repository.ListMessagesAsync(plat, chatId, cursor, limit, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            page = remote;
                        }
                    }

                    // Adapter history metadata describes the remote fetch, not the local cache.
                    // A failed empty fetch must stay retryable even when cached messages exist.
                    bool? remoteComplete = remote.Complete;
                    if (remoteComplete == null && remote.Retryable == true) remoteComplete = false;
                    page.Complete = remoteComplete ?? page.Complete;
                    page.Retryable = remote.Retryable ?? page.Retryable;
                    if (!string.IsNullOrWhiteSpace(remote.Error)) page.Error = remote.Error;
                    if (remote.HasMore)
                    {
                        page.HasMore = true;
                        if (string.IsNullOrWhiteSpace(page.NextCursor) &&
                            !string.IsNullOrWhiteSpace(remote.NextCursor))
                        {
                            page.NextCursor = remote.NextCursor;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Keep the cached page usable, but tell the client that it can retry.
                    page.Retryable = true;
                    page.Complete = false;
                    if (string.IsNullOrWhiteSpace(page.Error))
                    {
                        page.Error = "Remote history is temporarily unavailable.";
                    }
                }
            }

            return OkResponse(id, JToken.FromObject(page));
        }

        private async Task<HubResponse> HandleMessagesSendAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            string? replyTo = p.Value<string>("reply_to_message_id");
            string? clientMsgId = p.Value<string>("client_msg_id");

            var segments = p["segments"]?.ToObject<List<HubSegmentDto>>() ?? new List<HubSegmentDto>();
            if (segments.Count == 0)
            {
                string? text = p.Value<string>("text");
                if (!string.IsNullOrEmpty(text))
                {
                    segments.Add(new HubSegmentDto { Type = "text", Text = text });
                }
            }

            if (!_adapters.TryGetValue(plat, out var adapter))
            {
                return ErrorResponse(id, $"Adapter not registered for platform: {plat}");
            }

            var sent = await adapter.SendMessageAsync(chatId, segments, replyTo, clientMsgId, ct).ConfigureAwait(false);
            sent.Platform = plat;
            sent.ChatId = chatId;
            sent.IsOutgoing = true;
            if (sent.Timestamp <= 0)
            {
                sent.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            await _repository.UpsertMessageAsync(sent, ct).ConfigureAwait(false);

            string normalized = BuildEchoMatchKey(sent.Segments ?? segments);
            TrackPendingOutgoing(plat, chatId, normalized, sent.Timestamp, sent.MessageId, clientMsgId);

            return OkResponse(id, JToken.FromObject(sent));
        }

        private async Task<HubResponse> HandleMessagesRecallAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? throw new ArgumentException("chat_id is required");
            string messageId = p.Value<string>("message_id") ?? throw new ArgumentException("message_id is required");

            if (!_adapters.TryGetValue(plat, out var adapter))
            {
                return ErrorResponse(id, $"Adapter not registered for platform: {plat}");
            }

            bool ok = await adapter.RecallMessageAsync(chatId, messageId, ct).ConfigureAwait(false);
            return OkResponse(id, new JObject { ["recalled"] = ok });
        }

        private async Task<HubResponse> HandleMessagesSearchAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string? plat = string.IsNullOrWhiteSpace(platform) || platform == HubPlatforms.All ? null : platform;
            string? chatId = p.Value<string>("chat_id");
            string query = p.Value<string>("query") ?? string.Empty;
            string? cursor = p.Value<string>("cursor");
            int limit = p.Value<int?>("limit") ?? 50;

            var page = await _repository.SearchMessagesAsync(plat, chatId, query, cursor, limit, ct).ConfigureAwait(false);
            return OkResponse(id, JToken.FromObject(page));
        }

        public async Task<string?> RefreshMediaUrlAsync(
            string? platform,
            string? chatId,
            string? messageId,
            string? resourceId,
            string kind,
            CancellationToken ct = default)
        {
            string? inferredPlatform = platform;
            if (string.IsNullOrWhiteSpace(inferredPlatform) && !string.IsNullOrWhiteSpace(chatId))
            {
                int colon = chatId.IndexOf(':');
                if (colon > 0) inferredPlatform = chatId.Substring(0, colon);
            }
            if (string.IsNullOrWhiteSpace(inferredPlatform) && !string.IsNullOrWhiteSpace(messageId))
            {
                int colon = messageId.IndexOf(':');
                if (colon > 0) inferredPlatform = messageId.Substring(0, colon);
            }

            if (string.IsNullOrWhiteSpace(inferredPlatform) || !_adapters.TryGetValue(inferredPlatform, out var adapter))
            {
                return null;
            }

            string normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(messageId))
            {
                try
                {
                    var latest = await adapter.FetchMessageAsync(chatId ?? string.Empty, messageId, ct).ConfigureAwait(false);
                    if (latest != null)
                    {
                        if (string.IsNullOrEmpty(latest.Platform)) latest.Platform = inferredPlatform;
                        if (!string.IsNullOrEmpty(chatId)) latest.ChatId = chatId;
                        await _repository.UpsertMessageAsync(latest, ct).ConfigureAwait(false);

                        HubSegmentDto? match = null;
                        if (latest.Segments != null)
                        {
                            foreach (var seg in latest.Segments)
                            {
                                if (seg == null) continue;
                                bool typeOk = string.Equals(seg.Type, normalizedKind, StringComparison.OrdinalIgnoreCase);
                                if (!typeOk) continue;
                                if (!string.IsNullOrWhiteSpace(resourceId) &&
                                    (string.Equals(seg.FileId, resourceId, StringComparison.Ordinal) ||
                                     string.Equals(seg.FileName, resourceId, StringComparison.Ordinal)))
                                {
                                    match = seg;
                                    break;
                                }
                                match ??= seg;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(match?.Url) &&
                            (match.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                             match.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                        {
                            return match.Url;
                        }

                        if (!string.IsNullOrWhiteSpace(match?.FileId))
                        {
                            resourceId = match.FileId;
                        }
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(resourceId))
            {
                try
                {
                    string? resolved = await adapter.ResolveMediaUrlAsync(resourceId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(resolved) &&
                        (resolved.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         resolved.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        return resolved;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private async Task<HubResponse> HandleMessageGetAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? string.Empty;
            string messageId = p.Value<string>("message_id") ?? throw new ArgumentException("message_id is required");

            if (!_adapters.TryGetValue(plat, out var adapter))
            {
                return OkResponse(id, JValue.CreateNull());
            }

            var msg = await adapter.FetchMessageAsync(chatId, messageId, ct).ConfigureAwait(false);
            if (msg != null)
            {
                if (string.IsNullOrEmpty(msg.Platform)) msg.Platform = plat;
                if (!string.IsNullOrEmpty(chatId)) msg.ChatId = chatId;
                await _repository.UpsertMessageAsync(msg, ct).ConfigureAwait(false);
                return OkResponse(id, JToken.FromObject(msg));
            }
            return OkResponse(id, JValue.CreateNull());
        }

        private async Task<HubResponse> HandleMediaResolveAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string resourceId = p.Value<string>("resource_id") ?? p.Value<string>("file") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(resourceId))
            {
                return OkResponse(id, new JObject { ["url"] = string.Empty });
            }

            if (resourceId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                resourceId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return OkResponse(id, new JObject { ["url"] = resourceId });
            }

            if (!_adapters.TryGetValue(plat, out var adapter))
            {
                return OkResponse(id, new JObject { ["url"] = string.Empty });
            }

            string? url = await adapter.ResolveMediaUrlAsync(resourceId, ct).ConfigureAwait(false);
            return OkResponse(id, new JObject { ["url"] = url ?? string.Empty });
        }

        private async Task<HubResponse> HandleFileResolveAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string chatId = p.Value<string>("chat_id") ?? string.Empty;
            string fileId = p.Value<string>("file_id") ?? p.Value<string>("file") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fileId) || !_adapters.TryGetValue(plat, out var adapter))
            {
                return OkResponse(id, new JObject { ["url"] = string.Empty });
            }

            string? url = await adapter.ResolveFileUrlAsync(chatId, fileId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(url))
            {
                // Sidecars expose media.resolve rather than a separate file.resolve verb.
                // History attachments carry a resolvable media resource id as their file_id.
                url = await adapter.ResolveMediaUrlAsync(fileId, ct).ConfigureAwait(false);
            }
            return OkResponse(id, new JObject { ["url"] = url ?? string.Empty });
        }

        private async Task<HubResponse> HandleForwardGetAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            string forwardId = p.Value<string>("forward_id") ?? p.Value<string>("id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(forwardId) || !_adapters.TryGetValue(plat, out var adapter))
            {
                return OkResponse(id, new JArray());
            }

            var items = await adapter.FetchForwardMessagesAsync(forwardId, ct).ConfigureAwait(false);
            return OkResponse(id, JArray.FromObject(items ?? Array.Empty<HubMessageDto>()));
        }

        private async Task<HubResponse> HandleStickersListAsync(string id, string? platform, JObject p, CancellationToken ct)
        {
            string plat = ResolvePlatform(platform, p);
            int count = p.Value<int?>("count") ?? 48;
            if (!_adapters.TryGetValue(plat, out var adapter))
            {
                return OkResponse(id, new JArray());
            }

            var stickers = await adapter.FetchCustomStickersAsync(count, ct).ConfigureAwait(false);
            return OkResponse(id, JArray.FromObject(stickers ?? Array.Empty<string>()));
        }

        private void OnAdapterEventReceived(object? sender, HubAdapterEvent e)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAdapterEventAsync(e, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[HubRouter] Failed handling adapter event '{e?.Event}' for '{e?.Platform}': {ex}");
                }
            });
        }

        public async Task HandleAdapterEventAsync(HubAdapterEvent e, CancellationToken ct = default)
        {
            if (e == null) return;

            long ts = e.Timestamp > 0 ? e.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if ((e.Event == "message.created" || e.Event == "message.synced" || e.Event == "message.updated") && e.Data != null)
            {
                bool isHistory = e.Event == "message.synced" || e.Data["is_history"]?.Value<bool>() == true;
                bool isUpdate = e.Event == "message.updated";
                var msg = e.Data.ToObject<HubMessageDto>();
                if (msg != null)
                {
                    if (string.IsNullOrEmpty(msg.Platform)) msg.Platform = e.Platform;
                    if (msg.Timestamp <= 0) msg.Timestamp = ts;

                    if (!isUpdate)
                    {
                        string? clientMsgId = e.Data["client_msg_id"]?.Value<string>();
                        if (!isHistory && msg.IsOutgoing && TryConsumePendingOutgoing(msg, clientMsgId, out var pending))
                        {
                            await _repository.ReplaceMessageIdAsync(
                                msg.Platform,
                                msg.ChatId,
                                pending.OptimisticMessageId,
                                msg.MessageId,
                                msg.Timestamp,
                                ct).ConfigureAwait(false);

                            var payload = JToken.FromObject(msg);
                            if (!string.IsNullOrEmpty(pending.OptimisticMessageId))
                            {
                                payload["replaced_message_id"] = pending.OptimisticMessageId;
                            }
                            if (!string.IsNullOrEmpty(pending.ClientMsgId))
                            {
                                payload["client_msg_id"] = pending.ClientMsgId;
                            }
                            await BroadcastEventAsync(new HubEvent
                            {
                                Event = "message.created",
                                Platform = e.Platform,
                                Timestamp = ts,
                                Data = payload
                            }, ct).ConfigureAwait(false);
                            return;
                        }
                    }

                    var outcome = await _repository.UpsertMessageAsync(msg, ct).ConfigureAwait(false);
                    if (!isUpdate && (isHistory || !outcome.Inserted))
                    {
                        return;
                    }
                    if (!isUpdate && !isHistory && outcome.Inserted && !msg.IsOutgoing)
                    {
                        await _repository.IncrementChatUnreadAsync(msg.Platform, msg.ChatId, ct).ConfigureAwait(false);
                        IncomingMessagePersisted?.Invoke(msg);
                    }
                }
            }
            else if (e.Event == "chat.updated" && e.Data != null)
            {
                var chat = e.Data.ToObject<HubChatDto>();
                if (chat != null)
                {
                    if (string.IsNullOrEmpty(chat.Platform)) chat.Platform = e.Platform;
                    await _repository.UpsertChatAsync(chat, ct).ConfigureAwait(false);
                }
            }
            else if (e.Event == "contacts.synced" && e.Data is JArray contactsArr)
            {
                var contacts = contactsArr.ToObject<List<HubContactDto>>();
                if (contacts != null && contacts.Count > 0)
                {
                    foreach (var c in contacts)
                    {
                        if (string.IsNullOrEmpty(c.Platform)) c.Platform = e.Platform;
                    }
                    await _repository.UpsertContactsAsync(e.Platform, contacts, ct).ConfigureAwait(false);
                }
                return;
            }
            else if (e.Event == "groups.synced" && e.Data is JArray groupsArr)
            {
                var groups = groupsArr.ToObject<List<HubGroupDto>>();
                if (groups != null && groups.Count > 0)
                {
                    foreach (var g in groups)
                    {
                        if (string.IsNullOrEmpty(g.Platform)) g.Platform = e.Platform;
                    }
                    await _repository.UpsertGroupsAsync(e.Platform, groups, ct).ConfigureAwait(false);
                }
                return;
            }
            else if (e.Event == "message.read" && e.Data is JObject readData)
            {
                string? readChatId = readData.Value<string>("chat_id");
                int? stillUnread = readData.Value<int?>("still_unread_count");
                if (!string.IsNullOrEmpty(readChatId) && stillUnread.HasValue && stillUnread.Value == 0)
                {
                    await BroadcastEventAsync(new HubEvent
                    {
                        Event = "chat.read",
                        Platform = e.Platform,
                        Timestamp = ts,
                        Data = new JObject
                        {
                            ["platform"] = e.Platform,
                            ["chat_id"] = readChatId,
                            ["unread_count"] = 0
                        }
                    }, ct).ConfigureAwait(false);
                }
            }

            await BroadcastEventAsync(new HubEvent
            {
                Event = e.Event,
                Platform = e.Platform,
                Timestamp = ts,
                Data = e.Data
            }, ct).ConfigureAwait(false);
        }

        private void TrackPendingOutgoing(
            string platform,
            string chatId,
            string normalizedText,
            long timestampMs,
            string optimisticMessageId,
            string? clientMsgId)
        {
            lock (_pendingLock)
            {
                PrunePendingLocked(timestampMs);
                _pendingSends.Add(new PendingOutgoingSend(
                    platform,
                    chatId,
                    normalizedText,
                    timestampMs,
                    optimisticMessageId,
                    clientMsgId));
            }
        }

        private bool TryConsumePendingOutgoing(
            HubMessageDto incoming,
            string? clientMsgId,
            out PendingOutgoingSend matched)
        {
            long nowMs = incoming.Timestamp > 0 ? incoming.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string normalized = BuildEchoMatchKey(incoming.Segments);

            lock (_pendingLock)
            {
                PrunePendingLocked(nowMs);

                if (!string.IsNullOrEmpty(clientMsgId))
                {
                    for (int i = 0; i < _pendingSends.Count; i++)
                    {
                        var p = _pendingSends[i];
                        if (!string.Equals(p.Platform, incoming.Platform, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(p.ChatId, incoming.ChatId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (string.Equals(p.ClientMsgId, clientMsgId, StringComparison.Ordinal) &&
                            Math.Abs(nowMs - p.TimestampMs) <= PendingEchoWindowMs)
                        {
                            matched = p;
                            _pendingSends.RemoveAt(i);
                            return true;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(normalized))
                {
                    for (int i = 0; i < _pendingSends.Count; i++)
                    {
                        var p = _pendingSends[i];
                        if (!string.Equals(p.Platform, incoming.Platform, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(p.ChatId, incoming.ChatId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (string.Equals(p.NormalizedText, normalized, StringComparison.Ordinal) &&
                            Math.Abs(nowMs - p.TimestampMs) <= PendingTextEchoWindowMs)
                        {
                            matched = p;
                            _pendingSends.RemoveAt(i);
                            return true;
                        }
                    }
                }
            }

            matched = default!;
            return false;
        }

        private void PrunePendingLocked(long referenceMs)
        {
            _pendingSends.RemoveAll(p => referenceMs - p.TimestampMs > PendingEchoWindowMs);
        }

        private static readonly Regex EchoFileTimestampPrefixRegex = new(@"^\d{6}_", RegexOptions.Compiled);

        private static string BuildEchoMatchKey(IEnumerable<HubSegmentDto>? segments)
        {
            if (segments == null) return string.Empty;
            string text = NormalizeSegmentsText(segments);
            if (!string.IsNullOrEmpty(text)) return text;

            foreach (var seg in segments)
            {
                if (seg != null &&
                    string.Equals(seg.Type, "file", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(seg.FileName))
                {
                    string name = EchoFileTimestampPrefixRegex.Replace(seg.FileName.Trim(), string.Empty);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return "file:" + name;
                    }
                }
            }
            return string.Empty;
        }

        private static string NormalizeSegmentsText(IEnumerable<HubSegmentDto>? segments)
        {
            if (segments == null) return string.Empty;
            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                if (!string.IsNullOrEmpty(seg.Text))
                {
                    sb.Append(seg.Text.Trim());
                }
            }
            return sb.ToString().Trim();
        }

        private string ResolvePlatform(string? platform, JObject p)
        {
            string? resolved = !string.IsNullOrWhiteSpace(platform) ? platform : p.Value<string>("platform");
            if (string.IsNullOrWhiteSpace(resolved) || resolved == HubPlatforms.All)
            {
                string? chatId = p.Value<string>("chat_id");
                if (!string.IsNullOrWhiteSpace(chatId))
                {
                    int colon = chatId.IndexOf(':');
                    if (colon > 0)
                    {
                        string prefix = chatId.Substring(0, colon).ToLowerInvariant();
                        if (_adapters.ContainsKey(prefix))
                        {
                            return prefix;
                        }
                    }
                }
                throw new ArgumentException("platform is required");
            }
            return resolved;
        }

        private static HubResponse OkResponse(string id, JToken data) => new()
        {
            Id = id,
            Ok = true,
            Data = data
        };

        private static HubResponse ErrorResponse(string id, string error) => new()
        {
            Id = id,
            Ok = false,
            Error = error
        };
    }
}
