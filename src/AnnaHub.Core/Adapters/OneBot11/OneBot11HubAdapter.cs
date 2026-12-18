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
        private readonly ConcurrentDictionary<string, string> _contactNames = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _groupNames = new(StringComparer.Ordinal);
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

            bool replyAdded = false;
            string? effectiveReplyId = replyToMessageId;
            if (!string.IsNullOrEmpty(effectiveReplyId))
            {
                obSegments.Add(new JObject
                {
                    ["type"] = "reply",
                    ["data"] = new JObject { ["id"] = StripPrefix(effectiveReplyId) }
                });
                replyAdded = true;
            }

            foreach (var seg in segments)
            {
                if (seg == null) continue;
                string segType = (seg.Type ?? string.Empty).ToLowerInvariant();
                if (segType == "reply")
                {
                    if (!replyAdded && !string.IsNullOrEmpty(seg.TargetId))
                    {
                        effectiveReplyId = seg.TargetId;
                        obSegments.Add(new JObject
                        {
                            ["type"] = "reply",
                            ["data"] = new JObject { ["id"] = StripPrefix(seg.TargetId) }
                        });
                        replyAdded = true;
                    }
                }
                else if (segType == "text")
                {
                    obSegments.Add(new JObject
                    {
                        ["type"] = "text",
                        ["data"] = new JObject { ["text"] = seg.Text ?? string.Empty }
                    });
                }
                else if (segType == "at" || segType == "mention")
                {
                    string qqVal = string.Equals(seg.TargetId, "all", StringComparison.OrdinalIgnoreCase)
                        ? "all"
                        : StripPrefix(seg.TargetId ?? string.Empty);
                    if (!string.IsNullOrEmpty(qqVal))
                    {
                        obSegments.Add(new JObject
                        {
                            ["type"] = "at",
                            ["data"] = new JObject { ["qq"] = qqVal }
                        });
                    }
                }
                else if (segType == "face")
                {
                    string faceId = !string.IsNullOrEmpty(seg.TargetId) ? seg.TargetId : (seg.Text ?? string.Empty);
                    if (!string.IsNullOrEmpty(faceId))
                    {
                        obSegments.Add(new JObject
                        {
                            ["type"] = "face",
                            ["data"] = new JObject { ["id"] = faceId }
                        });
                    }
                }
                else if (segType == "forward" && !string.IsNullOrEmpty(seg.TargetId))
                {
                    obSegments.Add(new JObject
                    {
                        ["type"] = "forward",
                        ["data"] = new JObject { ["id"] = seg.TargetId }
                    });
                }
                else if (segType == "image" || segType == "video" || segType == "file" || segType == "audio")
                {
                    string obType = segType == "audio" ? "record" : segType;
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
                ReplyToMessageId = effectiveReplyId,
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
                string rawCursor = cursor.Trim();
                bool isExplicitId = false;
                if (rawCursor.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
                {
                    isExplicitId = true;
                    rawCursor = rawCursor.Substring(3);
                }
                else if (rawCursor.StartsWith("seq:", StringComparison.OrdinalIgnoreCase))
                {
                    rawCursor = rawCursor.Substring(4);
                }
                else if (PgHubRepository.TryDecodeMsgCursor(rawCursor, out _, out string decodedMsgId))
                {
                    isExplicitId = true;
                    rawCursor = decodedMsgId;
                }

                string cleanCursor = StripPrefix(rawCursor);
                if (!string.IsNullOrEmpty(cleanCursor))
                {
                    if (long.TryParse(cleanCursor, out long parsedVal) && parsedVal != 0)
                    {
                        if (isExplicitId)
                        {
                            args["message_id"] = parsedVal;
                        }
                        else
                        {
                            args["message_seq"] = parsedVal;
                        }
                    }
                    else
                    {
                        args[isExplicitId ? "message_id" : "message_seq"] = cleanCursor;
                    }
                }
            }

            var resp = await CallApiAsync(action, args, ct).ConfigureAwait(false);
            var list = new List<HubMessageDto>();
            long earliestTime = long.MaxValue;
            string? earliestSeqCursor = null;
            string? earliestIdCursor = null;

            var messages = resp["data"]?["messages"] as JArray;
            if (messages != null)
            {
                foreach (var item in messages)
                {
                    if (item is not JObject obj) continue;
                    var mapped = MapOneBotMessage(obj, chatId);
                    list.Add(mapped);

                    long ts = mapped.Timestamp > 0 ? mapped.Timestamp : long.MaxValue;
                    if (ts < earliestTime || (ts == earliestTime && earliestIdCursor == null))
                    {
                        earliestTime = ts;
                        long? msgSeq = obj.Value<long?>("message_seq") ?? obj.Value<long?>("real_seq");
                        if (msgSeq.HasValue && msgSeq.Value != 0)
                        {
                            earliestSeqCursor = $"seq:{msgSeq.Value}";
                        }
                        else
                        {
                            earliestSeqCursor = null;
                        }
                        earliestIdCursor = !string.IsNullOrEmpty(mapped.MessageId) ? $"id:{mapped.MessageId}" : null;
                    }
                }
            }

            string? nextCursor = earliestSeqCursor ?? earliestIdCursor;
            return new HubPageResult<HubMessageDto>
            {
                Items = list,
                HasMore = list.Count >= Math.Max(1, limit - 1) && !string.IsNullOrEmpty(nextCursor),
                NextCursor = nextCursor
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

        public async Task<IReadOnlyList<string>> FetchCustomStickersAsync(int count = 48, CancellationToken ct = default)
        {
            var list = new List<string>();
            try
            {
                var resp = await CallApiAsync("fetch_custom_face", new JObject { ["count"] = count }, ct).ConfigureAwait(false);
                if (resp["data"] is JArray arr)
                {
                    foreach (var token in arr)
                    {
                        if (token == null) continue;
                        string? url = token.Type == JTokenType.Object ? token["url"]?.ToString() : token.ToString();
                        if (!string.IsNullOrEmpty(url))
                        {
                            list.Add(url);
                            if (count > 0 && list.Count >= count) break;
                        }
                    }
                }
            }
            catch
            {
                // Ignore if fetch_custom_face is not supported by the OneBot11 backend
            }
            return list;
        }

        public async Task SyncDirectoryAsync(CancellationToken ct = default)
        {
            var contactNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);

            try
            {
                var contacts = new List<HubContactDto>();
                bool loadedCategories = false;
                try
                {
                    var catResp = await CallApiAsync("get_friends_with_category", new JObject(), ct).ConfigureAwait(false);
                    if (catResp["data"] is JArray categories && categories.Count > 0)
                    {
                        int catIdx = 0;
                        foreach (var cat in categories)
                        {
                            string catName = cat["categoryName"]?.ToString() ?? "Friends";
                            int catOrder = cat["categorySortId"]?.Value<int?>() ?? cat["categoryId"]?.Value<int?>() ?? catIdx;
                            catIdx++;
                            if (cat["buddyList"] is not JArray buddies) continue;
                            foreach (var f in buddies)
                            {
                                long rawUid = f.Value<long>("user_id");
                                if (rawUid == 0) continue;
                                string uid = $"qq:{rawUid}";
                                string nickname = f.Value<string>("nickname") ?? uid;
                                string? remark = f.Value<string>("remark");
                                string display = !string.IsNullOrWhiteSpace(remark) ? remark : nickname;
                                contactNames[rawUid.ToString()] = display;
                                _contactNames[rawUid.ToString()] = display;

                                contacts.Add(new HubContactDto
                                {
                                    Platform = Platform,
                                    UserId = uid,
                                    DisplayName = nickname,
                                    Remark = remark,
                                    CategoryName = catName,
                                    CategoryOrder = catOrder,
                                    AvatarUrl = $"https://q1.qlogo.cn/g?b=qq&nk={rawUid}&s=100"
                                });
                            }
                        }
                        loadedCategories = contacts.Count > 0;
                    }
                }
                catch
                {
                    // Fallback to get_friend_list below
                }

                if (!loadedCategories)
                {
                    var friendsResp = await CallApiAsync("get_friend_list", new JObject(), ct).ConfigureAwait(false);
                    if (friendsResp["data"] is JArray friends)
                    {
                        foreach (var f in friends)
                        {
                            long rawUid = f.Value<long>("user_id");
                            if (rawUid == 0) continue;
                            string uid = $"qq:{rawUid}";
                            string nickname = f.Value<string>("nickname") ?? uid;
                            string? remark = f.Value<string>("remark");
                            string display = !string.IsNullOrWhiteSpace(remark) ? remark : nickname;
                            contactNames[rawUid.ToString()] = display;
                            _contactNames[rawUid.ToString()] = display;

                            contacts.Add(new HubContactDto
                            {
                                Platform = Platform,
                                UserId = uid,
                                DisplayName = nickname,
                                Remark = remark,
                                CategoryName = "Friends",
                                CategoryOrder = 0,
                                AvatarUrl = $"https://q1.qlogo.cn/g?b=qq&nk={rawUid}&s=100"
                            });
                        }
                    }
                }

                if (contacts.Count > 0)
                {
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
                        _groupNames[rawGid.ToString()] = name;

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
                int? retcode = recentResp.Value<int?>("retcode");
                string? status = recentResp.Value<string>("status");
                if (recentResp["data"] is JArray recents)
                {
                    foreach (var r in recents)
                    {
                        string? peerUin = r["peerUin"]?.ToString()
                            ?? r["peer_uin"]?.ToString()
                            ?? r["peer_id"]?.ToString();
                        if (string.IsNullOrWhiteSpace(peerUin)) continue;

                        int chatTypeNum = r.Value<int?>("chatType") ?? r.Value<int?>("chat_type") ?? 1;
                        bool isGroup = chatTypeNum == 2;
                        string chatId = isGroup ? $"qq:group:{peerUin}" : $"qq:private:{peerUin}";
                        string? title = r["remark"]?.ToString()
                            ?? r["peerName"]?.ToString()
                            ?? r["peer_name"]?.ToString();
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            title = isGroup
                                ? (groupNames.TryGetValue(peerUin, out var gn) ? gn : peerUin)
                                : (contactNames.TryGetValue(peerUin, out var cn) ? cn : peerUin);
                        }

                        var lastObj = r["lastestMsg"] as JObject ?? r["last_message"] as JObject;
                        long msgTime = r.Value<long?>("msgTime") ?? r.Value<long?>("msg_time") ?? 0;
                        if (lastObj != null && lastObj["time"] != null)
                        {
                            msgTime = lastObj.Value<long?>("time") ?? msgTime;
                        }
                        if (msgTime > 0 && msgTime < 100_000_000_000L)
                        {
                            msgTime *= 1000;
                        }

                        string preview = string.Empty;
                        string lastMsgId = r["msgId"]?.ToString() ?? string.Empty;
                        if (lastObj != null)
                        {
                            if (string.IsNullOrEmpty(lastMsgId))
                            {
                                lastMsgId = lastObj["message_id"]?.ToString() ?? string.Empty;
                            }
                            var segs = ParseOneBotSegments(lastObj["message"], lastObj["raw_message"]?.ToString(), out _);
                            preview = BuildSegmentsPreview(segs);
                            if (isGroup && !string.IsNullOrWhiteSpace(preview))
                            {
                                string? senderNick = lastObj["sender"]?["card"]?.Value<string>();
                                if (string.IsNullOrWhiteSpace(senderNick))
                                {
                                    senderNick = lastObj["sender"]?["nickname"]?.Value<string>();
                                }
                                if (!string.IsNullOrWhiteSpace(senderNick))
                                {
                                    preview = $"{senderNick}: {preview}";
                                }
                            }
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
                            LastMessageId = string.IsNullOrEmpty(lastMsgId) ? string.Empty : $"qq:{lastMsgId}",
                            LastMessagePreview = preview,
                            LastMessageTime = msgTime
                        }, ct).ConfigureAwait(false);
                        recentCount++;
                    }
                    Console.WriteLine($"[OneBot11] get_recent_contact status={status} retcode={retcode} synced={recentCount}");
                }
                else
                {
                    Console.WriteLine($"[OneBot11] get_recent_contact unavailable status={status} retcode={retcode} wording={recentResp.Value<string>("wording")}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[OneBot11] get_recent_contact failed: {ex.Message}");
            }
            _ = recentCount;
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
                        long targetNum = isGroup
                            ? obj.Value<long>("group_id")
                            : (postType == "message_sent" && obj["target_id"] != null
                                ? obj.Value<long>("target_id")
                                : obj.Value<long>("user_id"));
                        string targetStr = targetNum.ToString();
                        string chatId = isGroup ? $"qq:group:{targetStr}" : $"qq:private:{targetStr}";
                        var msg = MapOneBotMessage(obj, chatId);
                        msg.IsOutgoing = postType == "message_sent" || msg.SenderId == SelfId;

                        string chatTitle = isGroup
                            ? (_groupNames.TryGetValue(targetStr, out var gn) ? gn : (obj["group_name"]?.Value<string>() ?? targetStr))
                            : (_contactNames.TryGetValue(targetStr, out var cn) ? cn : msg.SenderName);
                        string chatAvatar = isGroup
                            ? $"https://p.qlogo.cn/gh/{targetStr}/{targetStr}/100"
                            : $"https://q1.qlogo.cn/g?b=qq&nk={targetStr}&s=100";
                        string preview = BuildSegmentsPreview(msg.Segments);
                        if (isGroup && !string.IsNullOrWhiteSpace(preview) && !string.IsNullOrWhiteSpace(msg.SenderName))
                        {
                            preview = $"{msg.SenderName}: {preview}";
                        }

                        EventReceived?.Invoke(this, new HubAdapterEvent
                        {
                            Platform = Platform,
                            Event = "chat.updated",
                            Timestamp = msg.Timestamp,
                            Data = JToken.FromObject(new HubChatDto
                            {
                                Platform = Platform,
                                ChatId = chatId,
                                ChatType = isGroup ? "group" : "private",
                                Title = chatTitle,
                                AvatarUrl = chatAvatar,
                                LastMessageId = msg.MessageId,
                                LastMessagePreview = preview,
                                LastMessageTime = msg.Timestamp
                            })
                        });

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
            long rawSenderId = obj.Value<long>("user_id");
            string senderId = $"qq:{rawSenderId}";
            string? senderName = obj["sender"]?["card"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(senderName))
            {
                senderName = obj["sender"]?["nickname"]?.Value<string>() ?? senderId;
            }

            var segments = ParseOneBotSegments(obj["message"], obj["raw_message"]?.ToString(), out string? replyToMessageId);

            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = $"qq:{obj.Value<long>("message_id")}",
                SenderId = senderId,
                SenderName = senderName,
                SenderAvatarUrl = rawSenderId > 0 ? $"https://q1.qlogo.cn/g?b=qq&nk={rawSenderId}&s=100" : string.Empty,
                ReplyToMessageId = replyToMessageId,
                Timestamp = timeSec * 1000,
                IsOutgoing = senderId == SelfId,
                Segments = segments
            };
        }

        private List<HubSegmentDto> ParseOneBotSegments(JToken? messageToken, string? rawMessage, out string? replyToMessageId)
        {
            replyToMessageId = null;
            var segments = new List<HubSegmentDto>();

            if (messageToken is JArray arr)
            {
                foreach (var item in arr)
                {
                    string? type = item.Value<string>("type");
                    var data = item["data"] as JObject;
                    switch (type)
                    {
                        case "text":
                            segments.Add(new HubSegmentDto { Type = "text", Text = data?.Value<string>("text") ?? string.Empty });
                            break;
                        case "at":
                        {
                            string? qq = data?.Value<string>("qq");
                            if (!string.IsNullOrEmpty(qq))
                            {
                                string targetName = data?.Value<string>("name") ?? string.Empty;
                                if (string.IsNullOrWhiteSpace(targetName) && !string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase))
                                {
                                    targetName = _contactNames.TryGetValue(qq, out var cn) ? cn : qq;
                                }
                                segments.Add(new HubSegmentDto
                                {
                                    Type = "at",
                                    TargetId = string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase) ? "all" : $"qq:{qq}",
                                    TargetName = string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase) ? "全体成员" : targetName,
                                    Text = string.Equals(qq, "all", StringComparison.OrdinalIgnoreCase) ? "@全体成员" : $"@{targetName}"
                                });
                            }
                            break;
                        }
                        case "face":
                            segments.Add(new HubSegmentDto
                            {
                                Type = "face",
                                TargetId = data?.Value<string>("id") ?? string.Empty,
                                Text = "[表情]"
                            });
                            break;
                        case "mface":
                        case "marketface":
                            segments.Add(new HubSegmentDto
                            {
                                Type = "text",
                                Text = data?.Value<string>("summary") ?? "[动画表情]"
                            });
                            break;
                        case "image":
                        case "video":
                        case "file":
                        case "record":
                            segments.Add(new HubSegmentDto
                            {
                                Type = type == "record" ? "audio" : type,
                                Url = data?.Value<string>("url") ?? data?.Value<string>("file"),
                                FileName = data?.Value<string>("file") ?? data?.Value<string>("name"),
                                Text = data?.Value<string>("summary")
                            });
                            break;
                        case "reply":
                        {
                            string? rid = data?.Value<string>("id");
                            if (!string.IsNullOrEmpty(rid))
                            {
                                replyToMessageId = $"qq:{rid}";
                            }
                            break;
                        }
                        case "forward":
                            segments.Add(new HubSegmentDto
                            {
                                Type = "forward",
                                TargetId = data?.Value<string>("id") ?? string.Empty,
                                Text = "[聊天记录]"
                            });
                            break;
                        case "json":
                        {
                            string preview = "[卡片消息]";
                            string? jsonText = data?.Value<string>("data");
                            if (!string.IsNullOrWhiteSpace(jsonText))
                            {
                                try
                                {
                                    var card = JObject.Parse(jsonText);
                                    string? prompt = card.Value<string>("prompt");
                                    if (!string.IsNullOrWhiteSpace(prompt)) preview = prompt;
                                }
                                catch { }
                            }
                            segments.Add(new HubSegmentDto { Type = "text", Text = preview });
                            break;
                        }
                    }
                }
            }

            if (segments.Count == 0 && !string.IsNullOrEmpty(rawMessage))
            {
                segments.Add(new HubSegmentDto { Type = "text", Text = rawMessage });
            }

            return segments;
        }

        private static string BuildSegmentsPreview(IReadOnlyList<HubSegmentDto> segments)
        {
            if (segments == null || segments.Count == 0) return string.Empty;
            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                switch (seg.Type)
                {
                    case "text":
                        sb.Append(seg.Text);
                        break;
                    case "at":
                        sb.Append(!string.IsNullOrEmpty(seg.Text) ? seg.Text : $"@{seg.TargetName ?? seg.TargetId}");
                        break;
                    case "face":
                        sb.Append("[表情]");
                        break;
                    case "image":
                        sb.Append(!string.IsNullOrEmpty(seg.Text) ? seg.Text : "[图片]");
                        break;
                    case "audio":
                        sb.Append("[语音]");
                        break;
                    case "video":
                        sb.Append("[视频]");
                        break;
                    case "file":
                        sb.Append(!string.IsNullOrEmpty(seg.FileName) ? $"[文件]{seg.FileName}" : "[文件]");
                        break;
                    case "forward":
                        sb.Append("[聊天记录]");
                        break;
                    default:
                        if (!string.IsNullOrEmpty(seg.Text)) sb.Append(seg.Text);
                        break;
                }
            }
            return sb.ToString().Trim();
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
