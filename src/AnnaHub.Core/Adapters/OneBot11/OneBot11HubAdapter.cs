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
using AnnaHub.Core.Media;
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
        private readonly string _historyCursorMode;
        private readonly IHubMediaStore? _mediaStore;
        private readonly HttpClient _httpClient = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JObject>> _pendingApi = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _contactNames = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _groupNames = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        private ClientWebSocket? _ws;
        private CancellationTokenSource? _cts;
        private Task? _receiveTask;
        private volatile string? _preferredIdCursorField;
        private int _groupSeedRunning;

        public OneBot11HubAdapter(
            string wsUrl,
            string? accessToken,
            IHubRepository repository,
            string historyCursorMode = "auto",
            IHubMediaStore? mediaStore = null)
        {
            _wsUrl = wsUrl ?? throw new ArgumentNullException(nameof(wsUrl));
            _accessToken = accessToken;
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _historyCursorMode = string.IsNullOrWhiteSpace(historyCursorMode)
                ? "auto"
                : historyCursorMode.Trim().ToLowerInvariant();
            _mediaStore = mediaStore;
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
                if (loginInfo["data"] is JObject data)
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
                    string mediaFile = await ResolveOutgoingMediaFileAsync(seg, ct).ConfigureAwait(false);
                    obSegments.Add(new JObject
                    {
                        ["type"] = obType,
                        ["data"] = new JObject { ["file"] = mediaFile }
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
            string? status = resp.Value<string>("status");
            int? retcode = resp.Value<int?>("retcode");
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || (retcode.HasValue && retcode.Value != 0))
            {
                string reason = resp.Value<string>("wording")
                    ?? resp.Value<string>("msg")
                    ?? resp.Value<string>("message")
                    ?? $"status={status ?? "unknown"}";
                throw new InvalidOperationException($"OneBot 11 {action} failed (retcode={retcode?.ToString() ?? "unknown"}): {reason}");
            }

            string? msgId = resp["data"] is JObject dataObj ? dataObj["message_id"]?.ToString() : null;
            if (string.IsNullOrWhiteSpace(msgId))
            {
                throw new InvalidOperationException($"OneBot 11 {action} succeeded without returning a message_id.");
            }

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
            object targetPeer = long.TryParse(nativeId, out long numId) ? numId : nativeId;

            bool hasCursorVal = false;
            bool isExplicitId = false;
            long cursorNumVal = 0;
            long cursorHintTs = 0;

            if (!string.IsNullOrEmpty(cursor))
            {
                string rawCursor = cursor.Trim();
                if (rawCursor.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
                {
                    isExplicitId = true;
                    rawCursor = rawCursor.Substring(3);
                }
                else if (rawCursor.StartsWith("seq:", StringComparison.OrdinalIgnoreCase))
                {
                    rawCursor = rawCursor.Substring(4);
                }
                else if (PgHubRepository.TryDecodeMsgCursor(rawCursor, out long decodedTs, out string decodedMsgId))
                {
                    isExplicitId = true;
                    cursorHintTs = decodedTs;
                    rawCursor = decodedMsgId;
                }

                string cleanCursor = StripPrefix(rawCursor);
                if (!string.IsNullOrEmpty(cleanCursor) && long.TryParse(cleanCursor, out long parsedVal) && parsedVal != 0)
                {
                    cursorNumVal = parsedVal;
                    hasCursorVal = true;
                }
            }

            if (!hasCursorVal)
            {
                return await FetchHistoryOnceAsync(action, isGroup, targetPeer, limit, null, null, cursor, cursorHintTs, ct).ConfigureAwait(false);
            }

            string primaryField;
            string? fallbackField = null;
            if (_historyCursorMode == "id")
            {
                primaryField = "message_id";
            }
            else if (_historyCursorMode == "seq")
            {
                primaryField = "message_seq";
            }
            else if (isExplicitId)
            {
                primaryField = _preferredIdCursorField ?? "message_seq";
                fallbackField = primaryField == "message_seq" ? "message_id" : "message_seq";
            }
            else
            {
                primaryField = "message_seq";
                fallbackField = "message_id";
            }

            var page = await FetchHistoryOnceAsync(action, isGroup, targetPeer, limit, primaryField, cursorNumVal, cursor, cursorHintTs, ct).ConfigureAwait(false);
            if (fallbackField != null && !page.HasMore)
            {
                var retryPage = await FetchHistoryOnceAsync(action, isGroup, targetPeer, limit, fallbackField, cursorNumVal, cursor, cursorHintTs, ct).ConfigureAwait(false);
                if (retryPage.HasMore && retryPage.Items != null && retryPage.Items.Count > 0)
                {
                    if (isExplicitId)
                    {
                        _preferredIdCursorField = fallbackField;
                    }
                    Console.WriteLine($"[OneBot11] history cursor fallback succeeded using {fallbackField}");
                    return retryPage;
                }
            }

            return page;
        }

        private async Task<HubPageResult<HubMessageDto>> FetchHistoryOnceAsync(
            string action,
            bool isGroup,
            object targetPeer,
            int limit,
            string? cursorField,
            long? cursorVal,
            string? originalCursor,
            long cursorHintTs,
            CancellationToken ct)
        {
            var args = new JObject
            {
                [isGroup ? "group_id" : "user_id"] = JToken.FromObject(targetPeer),
                ["count"] = limit
            };
            if (!string.IsNullOrEmpty(cursorField) && cursorVal.HasValue)
            {
                args[cursorField] = cursorVal.Value;
            }

            var resp = await CallApiAsync(action, args, ct).ConfigureAwait(false);
            int? retcode = resp.Value<int?>("retcode");
            if (retcode.HasValue && retcode.Value != 0)
            {
                return new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = false,
                    NextCursor = null
                };
            }

            var list = new List<HubMessageDto>();
            long earliestTime = long.MaxValue;
            long earliestSeqNum = 0;
            string? earliestCursor = null;

            var messages = (resp["data"] as JObject)?["messages"] as JArray ?? resp["data"] as JArray;
            if (messages != null)
            {
                foreach (var item in messages)
                {
                    if (item is not JObject obj) continue;
                    var mapped = MapOneBotMessage(obj, isGroup ? $"qq:group:{targetPeer}" : $"qq:private:{targetPeer}");
                    list.Add(mapped);

                    long? rawMsgSeq = obj.Value<long?>("message_seq") ?? obj.Value<long?>("real_seq");
                    string? itemCursor = null;
                    if (rawMsgSeq.HasValue && rawMsgSeq.Value != 0)
                    {
                        itemCursor = $"seq:{rawMsgSeq.Value}";
                    }
                    else if (!string.IsNullOrEmpty(mapped.MessageId))
                    {
                        itemCursor = $"id:{StripPrefix(mapped.MessageId)}";
                    }

                    long ts = mapped.Timestamp > 0 ? mapped.Timestamp : long.MaxValue;
                    bool isEarlier = ts < earliestTime ||
                        (ts == earliestTime && rawMsgSeq.HasValue && rawMsgSeq.Value > 0 && earliestSeqNum > 0 && rawMsgSeq.Value < earliestSeqNum);
                    if (earliestCursor == null || isEarlier)
                    {
                        earliestTime = ts;
                        earliestSeqNum = rawMsgSeq ?? 0;
                        earliestCursor = itemCursor;
                    }
                }
            }

            bool cursorMoved = !string.IsNullOrEmpty(earliestCursor) &&
                !string.Equals(earliestCursor, originalCursor, StringComparison.Ordinal);
            if (cursorMoved && cursorHintTs > 0 && earliestTime >= cursorHintTs)
            {
                // Backend returned the same or newer page instead of advancing older.
                cursorMoved = false;
            }

            return new HubPageResult<HubMessageDto>
            {
                Items = list,
                HasMore = list.Count > 0 && cursorMoved,
                NextCursor = earliestCursor
            };
        }

        public async Task<HubMessageDto?> FetchMessageAsync(string chatId, string messageId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(messageId)) return null;
            string rawId = StripPrefix(messageId);
            var args = new JObject
            {
                ["message_id"] = long.TryParse(rawId, out long numId) ? numId : rawId
            };
            var resp = await CallApiAsync("get_msg", args, ct).ConfigureAwait(false);
            if (resp["data"] is not JObject data) return null;

            string resolvedChatId = chatId;
            if (string.IsNullOrWhiteSpace(resolvedChatId))
            {
                bool isGroup = string.Equals(data.Value<string>("message_type"), "group", StringComparison.OrdinalIgnoreCase);
                resolvedChatId = isGroup
                    ? $"qq:group:{data.Value<long>("group_id")}"
                    : $"qq:private:{data.Value<long>("user_id")}";
            }
            return MapOneBotMessage(data, resolvedChatId);
        }

        public async Task<string?> ResolveMediaUrlAsync(string resourceId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(resourceId)) return null;
            if (IsHttpUrl(resourceId)) return resourceId;

            if (LooksLikeAudioFile(resourceId))
            {
                try
                {
                    var recResp = await CallApiAsync("get_record", new JObject
                    {
                        ["file"] = resourceId,
                        ["out_format"] = "mp3"
                    }, ct).ConfigureAwait(false);
                    var resolved = ExtractMediaResult(recResp, "audio/mp3");
                    if (!string.IsNullOrEmpty(resolved)) return resolved;
                }
                catch { }
            }

            if (LooksLikeImageFile(resourceId))
            {
                try
                {
                    var imgResp = await CallApiAsync("get_image", new JObject { ["file"] = resourceId }, ct).ConfigureAwait(false);
                    var resolved = ExtractMediaResult(imgResp, null);
                    if (!string.IsNullOrEmpty(resolved)) return resolved;
                }
                catch { }
            }

            try
            {
                var fileResp = await CallApiAsync("get_file", new JObject { ["file"] = resourceId, ["file_id"] = resourceId }, ct).ConfigureAwait(false);
                var resolved = ExtractMediaResult(fileResp, null);
                if (!string.IsNullOrEmpty(resolved)) return resolved;
            }
            catch { }

            return null;
        }

        public async Task<string?> ResolveFileUrlAsync(string chatId, string fileId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(fileId)) return null;
            if (IsHttpUrl(fileId)) return fileId;

            var (isGroup, nativeId) = ParseChatId(chatId ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(nativeId))
            {
                try
                {
                    string action = isGroup ? "get_group_file_url" : "get_private_file_url";
                    var args = new JObject
                    {
                        [isGroup ? "group_id" : "user_id"] = long.TryParse(nativeId, out long numId) ? numId : nativeId,
                        ["file_id"] = fileId
                    };
                    var resp = await CallApiAsync(action, args, ct).ConfigureAwait(false);
                    var url = ExtractMediaResult(resp, null);
                    if (!string.IsNullOrEmpty(url)) return url;
                }
                catch { }
            }

            try
            {
                var fallback = await CallApiAsync("get_file", new JObject { ["file_id"] = fileId, ["file"] = fileId }, ct).ConfigureAwait(false);
                return ExtractMediaResult(fallback, null);
            }
            catch
            {
                return null;
            }
        }

        public async Task<IReadOnlyList<HubMessageDto>> FetchForwardMessagesAsync(string forwardId, CancellationToken ct = default)
        {
            var result = new List<HubMessageDto>();
            if (string.IsNullOrWhiteSpace(forwardId)) return result;

            try
            {
                var resp = await CallApiAsync("get_forward_msg", new JObject
                {
                    ["id"] = forwardId,
                    ["message_id"] = forwardId
                }, ct).ConfigureAwait(false);

                var dataObj = resp["data"] as JObject;
                var nodes = dataObj?["messages"] as JArray ?? dataObj?["message"] as JArray ?? resp["data"] as JArray;
                if (nodes == null) return result;

                foreach (var token in nodes)
                {
                    if (token is not JObject node) continue;
                    var nodeData = node["data"] as JObject ?? node;
                    var senderObj = node["sender"] as JObject ?? nodeData["sender"] as JObject;
                    string rawSender = senderObj?["user_id"]?.ToString()
                        ?? nodeData["user_id"]?.ToString()
                        ?? nodeData["uin"]?.ToString()
                        ?? string.Empty;
                    string? senderName = senderObj?["card"]?.ToString();
                    if (string.IsNullOrWhiteSpace(senderName))
                    {
                        senderName = senderObj?["nickname"]?.ToString()
                            ?? nodeData["nickname"]?.ToString()
                            ?? nodeData["name"]?.ToString()
                            ?? rawSender;
                    }

                    var segToken = nodeData["message"] ?? nodeData["content"] ?? node["message"] ?? node["content"];
                    string? rawFallback = nodeData["raw_message"]?.ToString() ?? node["raw_message"]?.ToString();
                    var segs = ParseOneBotSegments(segToken, rawFallback, out string? replyTo);
                    long tsSec = nodeData["time"]?.Value<long?>() ?? node["time"]?.Value<long?>() ?? 0;
                    string msgId = nodeData["message_id"]?.ToString() ?? node["message_id"]?.ToString() ?? Guid.NewGuid().ToString("N");

                    result.Add(new HubMessageDto
                    {
                        Platform = Platform,
                        ChatId = string.Empty,
                        MessageId = $"qq:{msgId}",
                        SenderId = string.IsNullOrEmpty(rawSender) ? string.Empty : $"qq:{rawSender}",
                        SenderName = senderName ?? string.Empty,
                        SenderAvatarUrl = !string.IsNullOrEmpty(rawSender) && long.TryParse(rawSender, out _)
                            ? $"https://q1.qlogo.cn/g?b=qq&nk={rawSender}&s=100"
                            : string.Empty,
                        ReplyToMessageId = replyTo,
                        Timestamp = tsSec > 0 ? tsSec * 1000 : 0,
                        Segments = segs
                    });
                }
            }
            catch
            {
                // Return empty if get_forward_msg fails
            }

            return result;
        }

        private async Task<string> ResolveOutgoingMediaFileAsync(HubSegmentDto seg, CancellationToken ct)
        {
            if (_mediaStore != null)
            {
                string? localId = null;
                if (MediaProxyService.TryExtractLocalMediaId(seg.FileId, out var fromFileId))
                {
                    localId = fromFileId;
                }
                else if (MediaProxyService.TryExtractLocalMediaId(seg.Url, out var fromUrl))
                {
                    localId = fromUrl;
                }
                else if (!string.IsNullOrWhiteSpace(seg.FileId) && MediaProxyService.IsSafeMediaId(seg.FileId))
                {
                    localId = seg.FileId;
                }

                if (!string.IsNullOrEmpty(localId))
                {
                    var cached = await _mediaStore.ReadCachedMediaAsync(localId, ct).ConfigureAwait(false);
                    if (cached != null && cached.Data.Length > 0)
                    {
                        return $"base64://{Convert.ToBase64String(cached.Data)}";
                    }
                }
            }

            string raw = !string.IsNullOrEmpty(seg.Url) ? seg.Url : (seg.FileId ?? string.Empty);
            if (raw.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }
            if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int b64Idx = raw.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (b64Idx >= 0)
                {
                    return $"base64://{raw.Substring(b64Idx + ";base64,".Length)}";
                }
            }
            return raw;
        }

        private static bool IsHttpUrl(string? value)
            => !string.IsNullOrEmpty(value) &&
               (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        private static bool LooksLikeImageFile(string name)
        {
            string lower = name.ToLowerInvariant();
            return lower.EndsWith(".jpg") || lower.EndsWith(".jpeg") || lower.EndsWith(".png") ||
                   lower.EndsWith(".gif") || lower.EndsWith(".webp") || lower.EndsWith(".bmp");
        }

        private static bool LooksLikeAudioFile(string name)
        {
            string lower = name.ToLowerInvariant();
            return lower.EndsWith(".amr") || lower.EndsWith(".silk") || lower.EndsWith(".slk") ||
                   lower.EndsWith(".wav") || lower.EndsWith(".mp3") || lower.EndsWith(".ogg") ||
                   (!lower.Contains('.') && lower.Length > 0);
        }

        private static string? ExtractMediaResult(JObject? resp, string? base64Mime)
        {
            if (resp?["data"] is not JObject data) return null;
            string? url = data["url"]?.ToString();
            if (IsHttpUrl(url)) return url;

            string? b64 = data["base64"]?.ToString();
            if (!string.IsNullOrEmpty(b64))
            {
                return string.IsNullOrEmpty(base64Mime) ? $"base64://{b64}" : $"data:{base64Mime};base64,{b64}";
            }
            return null;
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

            if (recentCount == 0 && groupNames.Count > 0)
            {
                var groupsSnapshot = new List<KeyValuePair<string, string>>(groupNames);
                _ = Task.Run(() => SeedRecentGroupChatsAsync(groupsSnapshot, ct), ct);
            }
        }

        private async Task SeedRecentGroupChatsAsync(IReadOnlyList<KeyValuePair<string, string>> groups, CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _groupSeedRunning, 1, 0) != 0)
            {
                return;
            }

            int seeded = 0;
            try
            {
                using var gate = new SemaphoreSlim(4, 4);
                var tasks = new List<Task>(groups.Count);

                foreach (var kv in groups)
                {
                    if (ct.IsCancellationRequested) break;
                    string rawGid = kv.Key;
                    string groupName = kv.Value;

                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

                            var args = new JObject
                            {
                                ["group_id"] = long.TryParse(rawGid, out long gidNum) ? gidNum : rawGid,
                                ["count"] = 1
                            };
                            var resp = await CallApiAsync("get_group_msg_history", args, timeoutCts.Token).ConfigureAwait(false);
                            var messages = (resp["data"] as JObject)?["messages"] as JArray ?? resp["data"] as JArray;
                            if (messages == null || messages.Count == 0) return;

                            JObject? latestObj = null;
                            long latestTs = -1;
                            foreach (var item in messages)
                            {
                                if (item is not JObject obj) continue;
                                long t = obj.Value<long?>("time") ?? 0;
                                if (t >= latestTs)
                                {
                                    latestTs = t;
                                    latestObj = obj;
                                }
                            }
                            if (latestObj == null) return;

                            string chatId = $"qq:group:{rawGid}";
                            var msg = MapOneBotMessage(latestObj, chatId);
                            if (msg.Timestamp <= 0) return;

                            string preview = BuildSegmentsPreview(msg.Segments);
                            if (!string.IsNullOrWhiteSpace(preview) && !string.IsNullOrWhiteSpace(msg.SenderName))
                            {
                                preview = $"{msg.SenderName}: {preview}";
                            }

                            await _repository.UpsertMessageAsync(msg, ct).ConfigureAwait(false);
                            var chatDto = new HubChatDto
                            {
                                Platform = Platform,
                                ChatId = chatId,
                                ChatType = "group",
                                Title = groupName,
                                AvatarUrl = $"https://p.qlogo.cn/gh/{rawGid}/{rawGid}/100",
                                LastMessageId = msg.MessageId,
                                LastMessagePreview = preview,
                                LastMessageTime = msg.Timestamp
                            };
                            await _repository.UpsertChatAsync(chatDto, ct).ConfigureAwait(false);

                            EventReceived?.Invoke(this, new HubAdapterEvent
                            {
                                Platform = Platform,
                                Event = "chat.updated",
                                Timestamp = msg.Timestamp,
                                Data = JToken.FromObject(chatDto)
                            });
                            Interlocked.Increment(ref seeded);
                        }
                        catch
                        {
                            // Skip individual groups that fail or time out during startup seed
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }, ct));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
                Console.WriteLine($"[OneBot11] seeded {seeded}/{groups.Count} group chats via get_group_msg_history(count=1)");
            }
            catch
            {
                // Ignore cancellation / shutdown
            }
            finally
            {
                Interlocked.Exchange(ref _groupSeedRunning, 0);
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
                        {
                            string? mfaceUrl = data?.Value<string>("url");
                            string? mfaceSummary = data?.Value<string>("summary");
                            segments.Add(new HubSegmentDto
                            {
                                Type = "image",
                                Url = IsHttpUrl(mfaceUrl) ? mfaceUrl : string.Empty,
                                FileId = data?.Value<string>("emoji_id"),
                                Text = !string.IsNullOrEmpty(mfaceSummary) ? mfaceSummary : "[动画表情]"
                            });
                            break;
                        }
                        case "image":
                        {
                            string? imgUrl = data?.Value<string>("url");
                            string? imgFile = data?.Value<string>("file");
                            segments.Add(new HubSegmentDto
                            {
                                Type = "image",
                                Url = IsHttpUrl(imgUrl) ? imgUrl : (IsHttpUrl(imgFile) ? imgFile : string.Empty),
                                FileId = imgFile,
                                FileName = imgFile,
                                Text = data?.Value<string>("summary")
                            });
                            break;
                        }
                        case "video":
                        case "record":
                        {
                            string? mediaUrl = data?.Value<string>("url");
                            string? mediaFile = data?.Value<string>("file");
                            segments.Add(new HubSegmentDto
                            {
                                Type = type == "record" ? "audio" : "video",
                                Url = IsHttpUrl(mediaUrl) ? mediaUrl : (IsHttpUrl(mediaFile) ? mediaFile : string.Empty),
                                FileId = mediaFile,
                                FileName = mediaFile
                            });
                            break;
                        }
                        case "file":
                        {
                            string? fileUrl = data?.Value<string>("url");
                            string? fileId = data?.Value<string>("file_id") ?? data?.Value<string>("file");
                            string? fileName = data?.Value<string>("name") ?? data?.Value<string>("file");
                            long? fileSize = data?["file_size"]?.Value<long?>();
                            segments.Add(new HubSegmentDto
                            {
                                Type = "file",
                                Url = IsHttpUrl(fileUrl) ? fileUrl : string.Empty,
                                FileId = fileId,
                                FileName = fileName,
                                FileSize = fileSize
                            });
                            break;
                        }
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
                                Text = "[聊天记录]",
                                Raw = data?["content"]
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
                                    var detail = card["meta"]?["detail_1"] as JObject ?? card["meta"]?["news"] as JObject;
                                    string? title = detail?["title"]?.ToString();
                                    string? desc = detail?["desc"]?.ToString();
                                    string? url = detail?["qqdocurl"]?.ToString() ?? detail?["jumpUrl"]?.ToString();
                                    var parts = new List<string>();
                                    if (!string.IsNullOrWhiteSpace(prompt)) parts.Add(prompt.Trim());
                                    else if (!string.IsNullOrWhiteSpace(title)) parts.Add($"[卡片] {title.Trim()}");
                                    if (!string.IsNullOrWhiteSpace(desc) && !string.Equals(desc.Trim(), prompt?.Trim(), StringComparison.Ordinal)) parts.Add(desc.Trim());
                                    if (!string.IsNullOrWhiteSpace(url)) parts.Add(url.Trim());
                                    if (parts.Count > 0) preview = string.Join("\n", parts);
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
