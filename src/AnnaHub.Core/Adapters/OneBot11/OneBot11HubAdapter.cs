using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Adapters.OneBot11
{
    public sealed class OneBot11HubAdapter : IPlatformAdapter
    {
        private readonly string _wsUrl;
        private readonly string? _accessToken;
        private readonly IHubRepository _repository;
        private readonly HttpClient _httpClient = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JObject>> _pendingApi = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private ClientWebSocket? _ws;
        private CancellationTokenSource? _cts;
        private Task? _receiveTask;

        public OneBot11HubAdapter(string wsUrl, string? accessToken, IHubRepository repository)
        {
            _wsUrl = wsUrl ?? throw new ArgumentNullException(nameof(wsUrl));
            _accessToken = accessToken;
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        public string Platform => HubPlatforms.Qq;
        public string DisplayName => "QQ (OneBot 11)";
        public string? SelfId { get; private set; }
        public string? SelfDisplayName { get; private set; }
        public AdapterStatus Status { get; private set; } = AdapterStatus.Disconnected;
        public string? QrCodeData => null;

        public HubCapabilities Capabilities { get; } = new()
        {
            SupportsGroups = true,
            SupportsThreads = false,
            SupportsReactions = false,
            SupportsRecall = true,
            SupportsTyping = false,
            SupportsReadReceipts = true,
            SupportsMediaUpload = true
        };

        public event EventHandler<HubAdapterEvent>? EventReceived;

        public async Task StartAsync(CancellationToken ct = default)
        {
            if (Status == AdapterStatus.Connected) return;

            Status = AdapterStatus.Connecting;
            EmitStatus();

            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ws = new ClientWebSocket();
            if (!string.IsNullOrEmpty(_accessToken))
            {
                _ws.Options.SetRequestHeader("Authorization", $"Bearer {_accessToken}");
            }

            await _ws.ConnectAsync(new Uri(_wsUrl), _cts.Token).ConfigureAwait(false);
            Status = AdapterStatus.Connected;
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), _cts.Token);

            try
            {
                var loginInfo = await CallApiAsync("get_login_info", new JObject(), _cts.Token).ConfigureAwait(false);
                var data = loginInfo["data"];
                if (data != null)
                {
                    SelfId = $"qq:{data.Value<long>("user_id")}";
                    SelfDisplayName = data.Value<string>("nickname") ?? SelfId;
                }
            }
            catch
            {
                // Ignore if get_login_info fails during startup
            }

            EmitStatus();

            var syncToken = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncDirectoryAsync(syncToken).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort initial directory sync
                }
            }, syncToken);
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            Status = AdapterStatus.Disconnected;
            _cts?.Cancel();
            if (_ws != null && _ws.State == WebSocketState.Open)
            {
                try
                {
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", ct).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            _ws?.Dispose();
            _ws = null;
            EmitStatus();
        }

        public async Task<HubMessageDto> SendMessageAsync(
            string chatId,
            IReadOnlyList<HubSegmentDto> segments,
            string? replyToMessageId = null,
            string? clientMsgId = null,
            CancellationToken ct = default)
        {
            var (isGroup, nativeId) = ParseChatId(chatId);
            var obSegments = new JArray();

            if (!string.IsNullOrEmpty(replyToMessageId))
            {
                obSegments.Add(new JObject
                {
                    ["type"] = "reply",
                    ["data"] = new JObject { ["id"] = StripPrefix(replyToMessageId) }
                });
            }

            foreach (var seg in segments)
            {
                if (seg.Type == "text")
                {
                    obSegments.Add(new JObject
                    {
                        ["type"] = "text",
                        ["data"] = new JObject { ["text"] = seg.Text ?? string.Empty }
                    });
                }
                else if (seg.Type == "image" || seg.Type == "video" || seg.Type == "file" || seg.Type == "audio")
                {
                    string obType = seg.Type == "audio" ? "record" : seg.Type;
                    obSegments.Add(new JObject
                    {
                        ["type"] = obType,
                        ["data"] = new JObject { ["file"] = seg.Url ?? seg.FileId ?? string.Empty }
                    });
                }
            }

            string action = isGroup ? "send_group_msg" : "send_private_msg";
            var args = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = long.TryParse(nativeId, out long numId) ? numId : nativeId,
                ["message"] = obSegments
            };

            var resp = await CallApiAsync(action, args, ct).ConfigureAwait(false);
            string msgId = resp["data"]?["message_id"]?.ToString() ?? clientMsgId ?? Guid.NewGuid().ToString("N");

            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = $"qq:{msgId}",
                SenderId = SelfId ?? "qq:self",
                SenderName = SelfDisplayName ?? "Me",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReplyToMessageId = replyToMessageId,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto>(segments)
            };
        }

        public async Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(string chatId, string? cursor, int limit, CancellationToken ct = default)
        {
            var (isGroup, nativeId) = ParseChatId(chatId);
            string action = isGroup ? "get_group_msg_history" : "get_friend_msg_history";
            var args = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = long.TryParse(nativeId, out long numId) ? numId : nativeId,
                ["count"] = limit
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                args["message_seq"] = StripPrefix(cursor);
            }

            var resp = await CallApiAsync(action, args, ct).ConfigureAwait(false);
            var list = new List<HubMessageDto>();
            var messages = resp["data"]?["messages"] as JArray;
            if (messages != null)
            {
                foreach (var item in messages)
                {
                    if (item is JObject obj)
                    {
                        list.Add(MapOneBotMessage(obj, chatId));
                    }
                }
            }

            return new HubPageResult<HubMessageDto>
            {
                Items = list,
                HasMore = list.Count >= limit,
                NextCursor = list.Count > 0 ? list[0].MessageId : null
            };
        }

        public async Task<AdapterMediaResult?> FetchMediaAsync(string mediaIdOrUrl, CancellationToken ct = default)
        {
            if (Uri.TryCreate(mediaIdOrUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                byte[] data = await _httpClient.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
                return new AdapterMediaResult(data, "application/octet-stream");
            }
            return null;
        }

        public async Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default)
        {
            var (isGroup, nativeId) = ParseChatId(chatId);
            var args = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = long.TryParse(nativeId, out long numId) ? numId : nativeId
            };
            var resp = await CallApiAsync("mark_msg_as_read", args, ct).ConfigureAwait(false);
            return resp.Value<string>("status") == "ok" || resp.Value<int?>("retcode") == 0;
        }

        public async Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default)
        {
            var resp = await CallApiAsync("delete_msg", new JObject
            {
                ["message_id"] = long.TryParse(StripPrefix(messageId), out long numId) ? numId : StripPrefix(messageId)
            }, ct).ConfigureAwait(false);
            return resp.Value<string>("status") == "ok" || resp.Value<int?>("retcode") == 0;
        }

        public async Task SyncDirectoryAsync(CancellationToken ct = default)
        {
            var contactNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);

            try
            {
                var friendsResp = await CallApiAsync("get_friend_list", new JObject(), ct).ConfigureAwait(false);
                if (friendsResp["data"] is JArray friends)
                {
                    var contacts = new List<HubContactDto>();
                    foreach (var f in friends)
                    {
                        long rawUid = f.Value<long>("user_id");
                        if (rawUid == 0) continue;
                        string uid = $"qq:{rawUid}";
                        string nickname = f.Value<string>("nickname") ?? uid;
                        string? remark = f.Value<string>("remark");
                        string display = !string.IsNullOrWhiteSpace(remark) ? remark : nickname;
                        contactNames[rawUid.ToString()] = display;

                        contacts.Add(new HubContactDto
                        {
                            Platform = Platform,
                            UserId = uid,
                            DisplayName = nickname,
                            Remark = remark,
                            AvatarUrl = $"https://q1.qlogo.cn/g?b=qq&nk={rawUid}&s=100"
                        });
                    }
                    await _repository.UpsertContactsAsync(Platform, contacts, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // Keep syncing groups / recent chats even if friend list fails
            }

            try
            {
                var groupsResp = await CallApiAsync("get_group_list", new JObject(), ct).ConfigureAwait(false);
                if (groupsResp["data"] is JArray groups)
                {
                    var groupDtos = new List<HubGroupDto>();
                    foreach (var g in groups)
                    {
                        long rawGid = g.Value<long>("group_id");
                        if (rawGid == 0) continue;
                        string gid = $"qq:group:{rawGid}";
                        string name = g.Value<string>("group_name") ?? gid;
                        groupNames[rawGid.ToString()] = name;

                        groupDtos.Add(new HubGroupDto
                        {
                            Platform = Platform,
                            GroupId = gid,
                            Name = name,
                            MemberCount = g.Value<int?>("member_count") ?? 0,
                            AvatarUrl = $"https://p.qlogo.cn/gh/{rawGid}/{rawGid}/100"
                        });
                    }
                    await _repository.UpsertGroupsAsync(Platform, groupDtos, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // Keep syncing recent chats even if group list fails
            }

            int recentCount = 0;
            try
            {
                var recentResp = await CallApiAsync("get_recent_contact", new JObject { ["count"] = 50 }, ct).ConfigureAwait(false);
                if (recentResp["data"] is JArray recents)
                {
                    foreach (var r in recents)
                    {
                        string? peerUin = r["peerUin"]?.ToString() ?? r["peer_uin"]?.ToString();
                        if (string.IsNullOrWhiteSpace(peerUin)) continue;

                        int chatTypeNum = r.Value<int?>("chatType") ?? r.Value<int?>("chat_type") ?? 1;
                        bool isGroup = chatTypeNum == 2;
                        string chatId = isGroup ? $"qq:group:{peerUin}" : $"qq:private:{peerUin}";
                        string? title = r["peerName"]?.ToString() ?? r["peer_name"]?.ToString();
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            title = isGroup
                                ? (groupNames.TryGetValue(peerUin, out var gn) ? gn : peerUin)
                                : (contactNames.TryGetValue(peerUin, out var cn) ? cn : peerUin);
                        }

                        long msgTime = r.Value<long?>("msgTime") ?? r.Value<long?>("msg_time") ?? 0;
                        if (msgTime > 0 && msgTime < 100_000_000_000L)
                        {
                            msgTime *= 1000;
                        }

                        string preview = string.Empty;
                        if (r["lastestMsg"] is JObject lastObj)
                        {
                            preview = lastObj["raw_message"]?.ToString() ?? string.Empty;
                        }

                        await _repository.UpsertChatAsync(new HubChatDto
                        {
                            Platform = Platform,
                            ChatId = chatId,
                            ChatType = isGroup ? "group" : "private",
                            Title = title,
                            AvatarUrl = isGroup
                                ? $"https://p.qlogo.cn/gh/{peerUin}/{peerUin}/100"
                                : $"https://q1.qlogo.cn/g?b=qq&nk={peerUin}&s=100",
                            LastMessagePreview = preview,
                            LastMessageTime = msgTime
                        }, ct).ConfigureAwait(false);
                        recentCount++;
                    }
                }
            }
            catch
            {
                // OneBot 11 implementation may not support get_recent_contact
            }

            if (recentCount == 0)
            {
                foreach (var kv in groupNames)
                {
                    await _repository.UpsertChatAsync(new HubChatDto
                    {
                        Platform = Platform,
                        ChatId = $"qq:group:{kv.Key}",
                        ChatType = "group",
                        Title = kv.Value,
                        AvatarUrl = $"https://p.qlogo.cn/gh/{kv.Key}/{kv.Key}/100",
                        LastMessageTime = 0
                    }, ct).ConfigureAwait(false);
                }

                foreach (var kv in contactNames)
                {
                    await _repository.UpsertChatAsync(new HubChatDto
                    {
                        Platform = Platform,
                        ChatId = $"qq:private:{kv.Key}",
                        ChatType = "private",
                        Title = kv.Value,
                        AvatarUrl = $"https://q1.qlogo.cn/g?b=qq&nk={kv.Key}&s=100",
                        LastMessageTime = 0
                    }, ct).ConfigureAwait(false);
                }
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (_ws != null && _ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    string raw = Encoding.UTF8.GetString(ms.ToArray());
                    var obj = JObject.Parse(raw);

                    string? echo = obj.Value<string>("echo");
                    if (!string.IsNullOrEmpty(echo) && _pendingApi.TryRemove(echo, out var tcs))
                    {
                        tcs.TrySetResult(obj);
                        continue;
                    }

                    string? postType = obj.Value<string>("post_type");
                    if (postType == "message" || postType == "message_sent")
                    {
                        bool isGroup = obj.Value<string>("message_type") == "group";
                        string chatId = isGroup
                            ? $"qq:group:{obj.Value<long>("group_id")}"
                            : $"qq:private:{obj.Value<long>("user_id")}";
                        var msg = MapOneBotMessage(obj, chatId);
                        msg.IsOutgoing = postType == "message_sent" || msg.SenderId == SelfId;

                        EventReceived?.Invoke(this, new HubAdapterEvent
                        {
                            Platform = Platform,
                            Event = "message.created",
                            Timestamp = msg.Timestamp,
                            Data = JToken.FromObject(msg)
                        });
                    }
                    else if (postType == "notice" &&
                             (obj.Value<string>("notice_type") == "group_recall" || obj.Value<string>("notice_type") == "friend_recall"))
                    {
                        EventReceived?.Invoke(this, new HubAdapterEvent
                        {
                            Platform = Platform,
                            Event = "message.recalled",
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            Data = new JObject
                            {
                                ["message_id"] = $"qq:{obj.Value<long>("message_id")}"
                            }
                        });
                    }
                }
            }
            catch
            {
                Status = AdapterStatus.Disconnected;
                EmitStatus();
            }
        }

        private HubMessageDto MapOneBotMessage(JObject obj, string chatId)
        {
            long timeSec = obj.Value<long?>("time") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string senderId = $"qq:{obj.Value<long>("user_id")}";
            string senderName = obj["sender"]?["card"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(senderName))
            {
                senderName = obj["sender"]?["nickname"]?.Value<string>() ?? senderId;
            }

            var segments = new List<HubSegmentDto>();
            if (obj["message"] is JArray arr)
            {
                foreach (var item in arr)
                {
                    string? type = item.Value<string>("type");
                    var data = item["data"] as JObject;
                    if (type == "text")
                    {
                        segments.Add(new HubSegmentDto { Type = "text", Text = data?.Value<string>("text") ?? string.Empty });
                    }
                    else if (type == "image" || type == "video" || type == "file" || type == "record")
                    {
                        segments.Add(new HubSegmentDto
                        {
                            Type = type == "record" ? "audio" : type,
                            Url = data?.Value<string>("url") ?? data?.Value<string>("file")
                        });
                    }
                }
            }
            else if (obj["raw_message"] != null)
            {
                segments.Add(new HubSegmentDto { Type = "text", Text = obj.Value<string>("raw_message") });
            }

            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = $"qq:{obj.Value<long>("message_id")}",
                SenderId = senderId,
                SenderName = senderName,
                Timestamp = timeSec * 1000,
                IsOutgoing = senderId == SelfId,
                Segments = segments
            };
        }

        private async Task<JObject> CallApiAsync(string action, JObject args, CancellationToken ct)
        {
            if (_ws == null || _ws.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("OneBot 11 WebSocket is not connected.");
            }

            string echo = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingApi[echo] = tcs;

            var payload = new JObject
            {
                ["action"] = action,
                ["params"] = args,
                ["echo"] = echo
            };

            byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task.ConfigureAwait(false);
        }

        private void EmitStatus()
        {
            EventReceived?.Invoke(this, new HubAdapterEvent
            {
                Platform = Platform,
                Event = "platform.status",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = new JObject
                {
                    ["platform"] = Platform,
                    ["status"] = Status.ToString().ToLowerInvariant()
                }
            });
        }

        private static (bool IsGroup, string NativeId) ParseChatId(string chatId)
        {
            if (chatId.StartsWith("qq:group:", StringComparison.OrdinalIgnoreCase))
            {
                return (true, chatId.Substring("qq:group:".Length));
            }
            if (chatId.StartsWith("qq:private:", StringComparison.OrdinalIgnoreCase))
            {
                return (false, chatId.Substring("qq:private:".Length));
            }
            return (false, StripPrefix(chatId));
        }

        private static string StripPrefix(string id)
            => id.StartsWith("qq:", StringComparison.OrdinalIgnoreCase) ? id.Substring(3) : id;
    }
}
