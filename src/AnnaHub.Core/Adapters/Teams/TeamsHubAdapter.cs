using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Adapters.Teams
{
    public sealed class TeamsHubAdapter : IPlatformAdapter
    {
        private static readonly Regex EmojiTagRegex = new(@"<emoji[^>]*?(?:alt=""([^""]*)""|title=""([^""]*)"")[^>]*?>.*?</emoji>|<emoji[^>]*?(?:alt=""([^""]*)""|title=""([^""]*)"")[^>]*?/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex ImgTagRegex = new(@"<img[^>]*?(?:alt=""([^""]*)""|src=""([^""]*)"")[^>]*?/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex BrTagRegex = new(@"<br\s*/?>|</p\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SafeFileNameRegex = new(@"[^A-Za-z0-9._-]", RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex OneOnOneChatRegex = new(@"^19:([0-9a-fA-F-]{36})_([0-9a-fA-F-]{36})@unq\.gbl\.spaces$", RegexOptions.Compiled);

        // Full QQ face -> Unicode emoji mapping aligned with tools/teams-bridge/teams_bridge.py.
        private static readonly Dictionary<int, string> QqFaceEmojiMap = new()
        {
            [0] = "😮", [1] = "😣", [2] = "😍", [3] = "😳", [4] = "😎", [5] = "😭", [6] = "☺️",
            [7] = "🤐", [8] = "😴", [9] = "😭", [10] = "😳", [11] = "😡", [12] = "😜", [13] = "😁",
            [14] = "🙂", [15] = "😞", [16] = "😎", [18] = "😫", [19] = "🤮", [20] = "🤭", [21] = "😊",
            [22] = "🙄", [23] = "😤", [24] = "😋", [25] = "😪", [26] = "😨", [27] = "😓", [28] = "😄",
            [29] = "😌", [30] = "😤", [31] = "🤬", [32] = "❓", [33] = "🤫", [34] = "😵", [35] = "😖",
            [36] = "💀", [37] = "🔨", [38] = "👋", [39] = "😅", [40] = "🤧", [41] = "💣", [42] = "💩",
            [43] = "🐛", [46] = "🐷", [49] = "🤗", [50] = "🥺", [53] = "🍰", [54] = "⚡", [55] = "💣",
            [56] = "🔪", [57] = "⚽", [59] = "💩", [60] = "☕", [61] = "🍚", [63] = "🌹", [64] = "🥀",
            [66] = "❤️", [67] = "💔", [69] = "🎁", [74] = "☀️", [75] = "🌙", [76] = "👍", [77] = "👎",
            [78] = "🤝", [79] = "✌️", [85] = "💋", [86] = "😖", [89] = "🍉", [96] = "😰", [97] = "😅",
            [98] = "🤧", [99] = "👏", [100] = "😳", [101] = "😏", [102] = "😤", [103] = "😤", [104] = "🥱",
            [105] = "😒", [106] = "🥺", [107] = "🥹", [108] = "😈", [109] = "😘", [110] = "😨", [111] = "🥺",
            [112] = "🔪", [113] = "🍺", [114] = "🏀", [115] = "🏓", [116] = "💋", [118] = "🙏", [119] = "😏",
            [120] = "✊", [121] = "🤞", [122] = "🤟", [123] = "🙅", [124] = "👌", [125] = "🥰", [126] = "😡",
            [127] = "💫", [128] = "🙇", [129] = "👀", [136] = "🎊", [137] = "🧨", [138] = "🏮", [140] = "🎤",
            [144] = "🎉", [145] = "🙏", [146] = "💢", [147] = "🍭", [148] = "🍼", [151] = "✈️", [158] = "💵",
            [168] = "💊", [169] = "🔫", [171] = "🍵", [172] = "😜", [173] = "😭", [174] = "😒", [175] = "😏",
            [176] = "🤓", [177] = "😵", [178] = "😜", [179] = "🤩", [180] = "😳", [181] = "😏", [182] = "😂",
            [183] = "🧐", [185] = "🐴", [187] = "👻", [190] = "🌹", [192] = "🧧", [193] = "😊", [201] = "👍",
            [203] = "🤗", [212] = "😳", [262] = "😨", [264] = "🤦", [265] = "🙄", [266] = "🤭", [267] = "🙏",
            [268] = "❓", [270] = "😏", [271] = "😭", [272] = "😴", [277] = "🐶", [281] = "😒", [282] = "🤝",
            [284] = "😢", [285] = "🥰", [287] = "🥳", [289] = "🤩", [293] = "🐟", [294] = "🙏", [297] = "🙏",
            [298] = "💪", [299] = "🥹", [305] = "🥳", [306] = "🫶", [307] = "🫡", [311] = "🤯", [312] = "🥳",
            [314] = "🧐", [317] = "🫥", [318] = "🥹", [319] = "🫠", [320] = "🫣", [324] = "🫠", [326] = "🤐"
        };

        private const long MaxOutgoingWebhookFileBytes = 15L * 1024 * 1024;
        private sealed record TeamsReferenceAttachment(
            string FileName,
            string ContentUrl,
            string MimeType,
            string ChatId,
            string MessageId,
            string AttachmentId);

        private readonly string _bridgeRoot;
        private readonly bool _useRclone;
        private readonly IHubRepository _repository;
        private readonly IHubMediaStore? _mediaStore;
        private readonly bool _useWebhookSend;
        private readonly string? _sendWebhookUrl;
        private readonly string? _fetchFileWebhookUrl;
        private readonly HttpClient _httpClient;
        private readonly ConcurrentDictionary<string, TeamsReferenceAttachment> _referenceAttachments = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _resolvedFileUrls = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Task<string?>> _inFlightFileResolves = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _msgModtimes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _avatarModtimes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _avatarUrls = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _chatTitles = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenMessageKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingInboxDeletes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _selfNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _pollLock = new(1, 1);
        private readonly SemaphoreSlim _inboxLock = new(1, 1);
        private bool _initialized;
        private CancellationTokenSource? _cts;
        private Task? _pollTask;
        private Task? _inboxTask;

        public TeamsHubAdapter(
            string bridgeRoot,
            bool useRclone,
            IHubRepository repository,
            IHubMediaStore? mediaStore = null,
            bool useWebhookSend = false,
            string? sendWebhookUrl = null,
            HttpClient? httpClient = null,
            string? fetchFileWebhookUrl = null)
        {
            _bridgeRoot = bridgeRoot ?? throw new ArgumentNullException(nameof(bridgeRoot));
            _useRclone = useRclone;
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _mediaStore = mediaStore;
            _useWebhookSend = useWebhookSend;
            _sendWebhookUrl = string.IsNullOrWhiteSpace(sendWebhookUrl) ? null : sendWebhookUrl.Trim();
            _fetchFileWebhookUrl = string.IsNullOrWhiteSpace(fetchFileWebhookUrl) ? null : fetchFileWebhookUrl.Trim();
            _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        }

        public string Platform => HubPlatforms.Teams;
        public string DisplayName => "Microsoft Teams";
        public string? SelfId { get; private set; }
        public string? SelfDisplayName { get; private set; }
        public AdapterStatus Status { get; private set; } = AdapterStatus.Disconnected;
        public string? QrCodeData => null;

        public HubCapabilities Capabilities { get; } = new()
        {
            SupportsGroups = true,
            SupportsThreads = false,
            SupportsReactions = false,
            SupportsRecall = false,
            SupportsTyping = false,
            SupportsReadReceipts = false,
            SupportsMediaUpload = true
        };

        public event EventHandler<HubAdapterEvent>? EventReceived;

        public Task StartAsync(CancellationToken ct = default)
        {
            if (Status == AdapterStatus.Connected) return Task.CompletedTask;
            Status = AdapterStatus.Connected;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            EmitStatus();
            _pollTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
            _inboxTask = Task.Run(() => PollInboxLoopAsync(_cts.Token), _cts.Token);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = AdapterStatus.Disconnected;
            _cts?.Cancel();
            EmitStatus();
            return Task.CompletedTask;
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

        public async Task<HubMessageDto> SendMessageAsync(
            string chatId,
            IReadOnlyList<HubSegmentDto> segments,
            string? replyToMessageId = null,
            string? clientMsgId = null,
            CancellationToken ct = default)
        {
            string nativeChatId = StripPrefix(chatId);
            string msgId = clientMsgId ?? $"teams:outbox:{Guid.NewGuid():N}";
            var graphBody = await BuildGraphBodyAsync(segments, ct).ConfigureAwait(false);
            string plainText = string.Concat(segments.Select(s =>
            {
                if (s == null) return string.Empty;
                if (s.Type == "text") return s.Text ?? string.Empty;
                if (s.Type == "face")
                {
                    string rawFace = !string.IsNullOrEmpty(s.TargetId) ? s.TargetId : (s.Text ?? string.Empty);
                    return int.TryParse(rawFace, out int fid) ? MapQqFaceToEmoji(fid) : $"[表情:{rawFace}]";
                }
                return string.Empty;
            }));

            var outboxItem = new JObject
            {
                ["chatId"] = nativeChatId,
                ["clientMsgId"] = msgId,
                ["text"] = plainText,
                ["graphBody"] = graphBody,
                ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            if (_useWebhookSend && !string.IsNullOrEmpty(_sendWebhookUrl))
            {
                var nonImageFile = segments.FirstOrDefault(s =>
                    s != null &&
                    string.Equals(s.Type, "file", StringComparison.OrdinalIgnoreCase) &&
                    !(s.MimeType ?? InferMimeFromFileName(s.FileName) ?? InferMimeFromFileName(s.Url) ?? string.Empty)
                        .StartsWith("image/", StringComparison.OrdinalIgnoreCase));
                if (nonImageFile != null)
                {
                    var resolution = await LocalOutgoingMediaResolver.ResolveAsync(nonImageFile, _mediaStore, ct: ct).ConfigureAwait(false);
                    if (resolution.Kind is OutgoingMediaKind.LocalBytes or OutgoingMediaKind.Base64Bytes && resolution.Media != null)
                    {
                        if (resolution.Media.Data.Length > 0 && resolution.Media.Data.Length <= MaxOutgoingWebhookFileBytes)
                        {
                            string safeName = SanitizeOutgoingFileName(nonImageFile.FileName);
                            string mime = !string.IsNullOrWhiteSpace(resolution.Media.MimeType)
                                ? resolution.Media.MimeType
                                : (nonImageFile.MimeType ?? InferMimeFromFileName(safeName) ?? "application/octet-stream");
                            outboxItem["fileName"] = $"{DateTime.UtcNow:HHmmss}_{safeName}";
                            outboxItem["mimeType"] = mime;
                            outboxItem["fileBase64"] = Convert.ToBase64String(resolution.Media.Data);
                        }
                        else if (resolution.Media.Data.Length > MaxOutgoingWebhookFileBytes)
                        {
                            Console.WriteLine($"[Teams] outgoing file exceeds 15 MB webhook cap: {nonImageFile.FileName} ({resolution.Media.Data.Length} bytes)");
                            outboxItem["graphBody"] = BuildGraphBody(new[]
                            {
                                new HubSegmentDto { Type = "text", Text = $"[檔案過大 (>15MB): {nonImageFile.FileName ?? "file"}]" }
                            });
                        }
                    }
                }
            }

            string json = outboxItem.ToString(Formatting.None);
            if (_useWebhookSend && !string.IsNullOrEmpty(_sendWebhookUrl))
            {
                await PostWebhookAsync(_sendWebhookUrl!, json, "send", ct).ConfigureAwait(false);
            }
            else
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string fileName = $"msg_{nowMs}_{Guid.NewGuid().ToString("N").Substring(0, 6)}.json";
                await WriteBridgeFileAsync("outbox", fileName, json, ct).ConfigureAwait(false);
            }

            var normalizedSegments = NormalizeOutgoingSegmentsForEcho(segments);
            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = msgId,
                SenderId = SelfId != null ? $"teams:{SelfId}" : "teams:self",
                SenderName = SelfDisplayName ?? "Me",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReplyToMessageId = replyToMessageId,
                IsOutgoing = true,
                Segments = normalizedSegments
            };
        }

        public static List<HubSegmentDto> NormalizeOutgoingSegmentsForEcho(IReadOnlyList<HubSegmentDto>? segments)
        {
            var result = new List<HubSegmentDto>();
            if (segments == null) return result;
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                if (string.Equals(seg.Type, "face", StringComparison.OrdinalIgnoreCase))
                {
                    string rawFace = !string.IsNullOrEmpty(seg.TargetId) ? seg.TargetId : (seg.Text ?? string.Empty);
                    string emoji = int.TryParse(rawFace, out int fid) ? MapQqFaceToEmoji(fid) : $"[表情:{rawFace}]";
                    result.Add(new HubSegmentDto { Type = "text", Text = emoji });
                }
                else
                {
                    result.Add(seg);
                }
            }
            return result;
        }

        public Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(string chatId, string? cursor, int limit, CancellationToken ct = default)
            => _repository.ListMessagesAsync(Platform, chatId, cursor, limit, ct);

        public Task<AdapterMediaResult?> FetchMediaAsync(string mediaIdOrUrl, CancellationToken ct = default)
            => Task.FromResult<AdapterMediaResult?>(null);

        public Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task SyncDirectoryAsync(CancellationToken ct = default)
            => PollOnceAsync(ct);

        public static JToken DecodeBomJson(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return new JObject();
            string cleaned = raw.TrimStart('\ufeff', '\u200b', ' ', '\t', '\r', '\n');
            return JToken.Parse(cleaned);
        }

        public static string? DetectSelfAadFromChatIds(IEnumerable<string> chatIds)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total1on1 = 0;

            foreach (string id in chatIds)
            {
                var m = OneOnOneChatRegex.Match(id ?? string.Empty);
                if (!m.Success) continue;
                total1on1++;

                string g1 = m.Groups[1].Value.ToLowerInvariant();
                string g2 = m.Groups[2].Value.ToLowerInvariant();
                counts[g1] = counts.TryGetValue(g1, out int c1) ? c1 + 1 : 1;
                if (!string.Equals(g1, g2, StringComparison.OrdinalIgnoreCase))
                {
                    counts[g2] = counts.TryGetValue(g2, out int c2) ? c2 + 1 : 1;
                }
            }

            if (total1on1 == 0 || counts.Count == 0) return null;
            return counts.OrderByDescending(kv => kv.Value).First().Key;
        }

        public static string MapQqFaceToEmoji(int faceId)
            => QqFaceEmojiMap.TryGetValue(faceId, out string? emoji) ? emoji : $"[face:{faceId}]";

        private static string BuildTeamsPreviewText(IReadOnlyList<HubSegmentDto>? segments)
        {
            if (segments == null || segments.Count == 0) return string.Empty;
            var parts = new List<string>();
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                if (!string.IsNullOrWhiteSpace(seg.Text))
                {
                    parts.Add(seg.Text.Trim());
                }
                else if (string.Equals(seg.Type, "image", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add("[image]");
                }
                else if (string.Equals(seg.Type, "video", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add("[video]");
                }
                else if (string.Equals(seg.Type, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add("[audio]");
                }
                else if (string.Equals(seg.Type, "file", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(!string.IsNullOrWhiteSpace(seg.FileName) ? $"[file: {seg.FileName}]" : "[file]");
                }
            }
            return string.Join(" ", parts).Trim();
        }

        public static string ExtractTeamsText(string? htmlContent, JArray? attachments = null, HashSet<string>? resolvedAttachmentKeys = null)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(htmlContent))
            {
                string s = EmojiTagRegex.Replace(htmlContent, m =>
                {
                    string alt = !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[3].Value;
                    string title = !string.IsNullOrEmpty(m.Groups[2].Value) ? m.Groups[2].Value : m.Groups[4].Value;
                    return !string.IsNullOrEmpty(alt) ? alt : (!string.IsNullOrEmpty(title) ? $"[{title}]" : "[表情]");
                });
                s = ImgTagRegex.Replace(s, m =>
                {
                    string alt = m.Groups[1].Value;
                    return !string.IsNullOrEmpty(alt) ? alt : "[image]";
                });
                s = BrTagRegex.Replace(s, "\n");
                s = HtmlTagRegex.Replace(s, string.Empty);
                s = WebUtility.HtmlDecode(s).Trim();
                if (!string.IsNullOrEmpty(s)) sb.Append(s);
            }

            if (attachments != null)
            {
                foreach (var att in attachments)
                {
                    string? attId = att["id"]?.Value<string>();
                    string? name = att["name"]?.Value<string>();
                    if (resolvedAttachmentKeys != null &&
                        ((!string.IsNullOrEmpty(attId) && resolvedAttachmentKeys.Contains(attId)) ||
                         (!string.IsNullOrEmpty(name) && resolvedAttachmentKeys.Contains(name))))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(name))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append($"[attachment: {name}]");
                        continue;
                    }

                    string? contentType = att["contentType"]?.Value<string>();
                    if (!string.IsNullOrEmpty(contentType) && contentType.Contains("card", StringComparison.OrdinalIgnoreCase))
                    {
                        string cardText = ExtractCardText(att["content"]);
                        if (!string.IsNullOrEmpty(cardText))
                        {
                            if (sb.Length > 0) sb.Append('\n');
                            sb.Append(cardText);
                        }
                        else
                        {
                            if (sb.Length > 0) sb.Append(' ');
                            sb.Append("[card]");
                        }
                    }
                }
            }

            return sb.ToString().Trim();
        }

        private static string ExtractCardText(JToken? contentToken)
        {
            if (contentToken == null) return string.Empty;
            JToken? parsed = contentToken;
            if (contentToken.Type == JTokenType.String)
            {
                string raw = contentToken.Value<string>() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
                try
                {
                    parsed = JToken.Parse(raw);
                }
                catch
                {
                    return raw.Length > 300 ? raw.Substring(0, 300) + "..." : raw;
                }
            }

            var lines = new List<string>();
            CollectCardStrings(parsed, lines, 0);
            var joined = string.Join("\n", lines.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct());
            return joined.Length > 600 ? joined.Substring(0, 600) + "..." : joined;
        }

        private static void CollectCardStrings(JToken? node, List<string> lines, int depth)
        {
            if (node == null || depth > 8 || lines.Count >= 16) return;
            if (node is JObject obj)
            {
                string? title = obj["title"]?.Value<string>();
                string? subtitle = obj["subtitle"]?.Value<string>();
                string? text = obj["text"]?.Value<string>();
                string? val = obj["value"]?.Value<string>();
                string? type = obj["type"]?.Value<string>();

                if (string.Equals(type, "Fact", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(val))
                {
                    lines.Add($"{title}: {val}");
                    return;
                }
                if (!string.IsNullOrWhiteSpace(title)) lines.Add(title.Trim());
                if (!string.IsNullOrWhiteSpace(subtitle)) lines.Add(subtitle.Trim());
                if (!string.IsNullOrWhiteSpace(text)) lines.Add(text.Trim());

                if (obj["body"] != null) CollectCardStrings(obj["body"], lines, depth + 1);
                if (obj["items"] != null) CollectCardStrings(obj["items"], lines, depth + 1);
                if (obj["columns"] != null) CollectCardStrings(obj["columns"], lines, depth + 1);
                if (obj["facts"] != null) CollectCardStrings(obj["facts"], lines, depth + 1);
            }
            else if (node is JArray arr)
            {
                foreach (var child in arr)
                {
                    CollectCardStrings(child, lines, depth + 1);
                    if (lines.Count >= 16) break;
                }
            }
        }

        public Task<string?> ResolveFileUrlAsync(string chatId, string fileId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(fileId)) return Task.FromResult<string?>(null);
            if (_resolvedFileUrls.TryGetValue(fileId, out var cached) && !string.IsNullOrWhiteSpace(cached))
            {
                if (_mediaStore is not MediaProxyService mp || mp.CachedFileExists(cached))
                {
                    return Task.FromResult<string?>(cached);
                }
                _resolvedFileUrls.TryRemove(fileId, out _);
            }
            if (!_referenceAttachments.TryGetValue(fileId, out var info))
            {
                return Task.FromResult<string?>(null);
            }
            if (string.IsNullOrWhiteSpace(_fetchFileWebhookUrl) || _mediaStore is not MediaProxyService proxy)
            {
                return Task.FromResult<string?>(null);
            }

            return _inFlightFileResolves.GetOrAdd(fileId, _ => ResolveFileUrlCoreAsync(fileId, info, proxy, ct));
        }

        private async Task<string?> ResolveFileUrlCoreAsync(string fileId, TeamsReferenceAttachment info, MediaProxyService proxy, CancellationToken ct)
        {
            string requestId = $"f_{Guid.NewGuid():N}";
            string binRel = $"files/{requestId}.bin";
            string errRel = $"files/{requestId}.err";
            try
            {
                var payload = new JObject
                {
                    ["requestId"] = requestId,
                    ["chatId"] = StripPrefix(info.ChatId),
                    ["messageId"] = info.MessageId,
                    ["attachmentId"] = info.AttachmentId,
                    ["fileName"] = info.FileName,
                    ["contentUrl"] = info.ContentUrl
                };

                await PostWebhookAsync(_fetchFileWebhookUrl!, payload.ToString(Formatting.None), "fetch_file", ct).ConfigureAwait(false);

                var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
                while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    if (await BridgeFileExistsAsync(errRel, ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    byte[]? bytes = await ReadBridgeBytesAsync(binRel, ct).ConfigureAwait(false);
                    if (bytes != null && bytes.Length > 0)
                    {
                        string safeName = SanitizeOutgoingFileName(info.FileName);
                        string mime = string.IsNullOrWhiteSpace(info.MimeType) ? "application/octet-stream" : info.MimeType;
                        await using var ms = new MemoryStream(bytes);
                        var (_, url) = await proxy.SaveUploadAsync(ms, safeName, mime, ct, persistent: false).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            var sep = url.Contains('?') ? "&" : "?";
                            var namedUrl = $"{url}{sep}name={Uri.EscapeDataString(safeName)}";
                            _resolvedFileUrls[fileId] = namedUrl;
                            return namedUrl;
                        }
                        return null;
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Teams] ResolveFileUrlAsync failed ({info.FileName}): {ex.Message}");
                return null;
            }
            finally
            {
                _inFlightFileResolves.TryRemove(fileId, out _);
                try { await DeleteBridgeFileAsync("files", $"{requestId}.bin", CancellationToken.None).ConfigureAwait(false); } catch { }
                try { await DeleteBridgeFileAsync("files", $"{requestId}.err", CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }

        private (List<HubSegmentDto> Files, HashSet<string> HandledKeys) ExtractPendingReferenceFileSegments(
            JArray? attachments,
            HashSet<string> alreadyResolvedKeys,
            string chatId,
            string rawMid)
        {
            var files = new List<HubSegmentDto>();
            var handled = new HashSet<string>(alreadyResolvedKeys, StringComparer.OrdinalIgnoreCase);
            if (attachments == null || attachments.Count == 0) return (files, handled);

            foreach (var tok in attachments)
            {
                if (tok is not JObject att) continue;
                string? attId = att["id"]?.Value<string>();
                string? name = att["name"]?.Value<string>();
                string? contentUrl = att["contentUrl"]?.Value<string>();
                string? contentType = att["contentType"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if ((!string.IsNullOrWhiteSpace(attId) && handled.Contains(attId!)) || handled.Contains(name!)) continue;

                bool isRef = string.Equals(contentType, "reference", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(contentUrl) && string.IsNullOrWhiteSpace(att["content"]?.ToString()));
                if (!isRef) continue;

                string mime = InferMimeFromFileName(name) ?? "application/octet-stream";
                // Keep image attachments on the existing inline/loading-card pipeline.
                if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) continue;

                string idToken = SafeFileNameRegex.Replace(!string.IsNullOrWhiteSpace(attId) ? attId! : name!, "_");
                string fileId = $"teamsref:{rawMid}:{idToken}";
                if (!string.IsNullOrWhiteSpace(contentUrl))
                {
                    _referenceAttachments[fileId] = new TeamsReferenceAttachment(
                        FileName: name!,
                        ContentUrl: contentUrl!,
                        MimeType: mime,
                        ChatId: chatId,
                        MessageId: rawMid,
                        AttachmentId: attId ?? string.Empty);
                }

                files.Add(new HubSegmentDto
                {
                    Type = "file",
                    FileId = fileId,
                    FileName = name,
                    MimeType = mime,
                    Url = string.Empty
                });
                if (!string.IsNullOrWhiteSpace(attId)) handled.Add(attId!);
                handled.Add(name!);
            }

            return (files, handled);
        }

        private static string SanitizeOutgoingFileName(string? rawName)
        {
            var baseName = Path.GetFileName((rawName ?? "file.bin").Trim());
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "file.bin";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(baseName.Length);
            foreach (var ch in baseName)
            {
                sb.Append(Array.IndexOf(invalid, ch) >= 0 || ch == '#' || ch == '%' || ch == '&' ? '_' : ch);
            }
            var cleaned = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(cleaned)) return "file.bin";
            if (cleaned.Length > 120)
            {
                var ext = Path.GetExtension(cleaned);
                if (ext.Length > 16) ext = ext.Substring(0, 16);
                cleaned = cleaned.Substring(0, 120 - ext.Length) + ext;
            }
            return cleaned;
        }

        public async Task<(List<HubSegmentDto> Media, HashSet<string> ResolvedKeys)> ExtractAttachmentMediaAsync(
            JArray? attachments,
            JArray? attachmentContents,
            string rawMid,
            CancellationToken ct)
        {
            var media = new List<HubSegmentDto>();
            var resolvedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_mediaStore is not MediaProxyService proxy)
            {
                return (media, resolvedKeys);
            }

            var metaById = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            if (attachments != null)
            {
                foreach (var tok in attachments)
                {
                    if (tok is JObject attObj)
                    {
                        var aid = attObj["id"]?.Value<string>();
                        if (!string.IsNullOrWhiteSpace(aid))
                        {
                            metaById[aid!] = attObj;
                        }
                    }
                }
            }

            async Task ProcessArrayAsync(JArray? arr)
            {
                if (arr == null || arr.Count == 0) return;
                foreach (var tok in arr)
                {
                    if (tok is not JObject item) continue;
                    string? attId = item["id"]?.Value<string>();
                    JObject? meta = (!string.IsNullOrWhiteSpace(attId) && metaById.TryGetValue(attId!, out var m)) ? m : null;
                    string? fileName = item["name"]?.Value<string>() ?? meta?["name"]?.Value<string>();

                    if (!string.IsNullOrWhiteSpace(attId) && resolvedKeys.Contains(attId!)) continue;
                    if (string.IsNullOrWhiteSpace(attId) && !string.IsNullOrWhiteSpace(fileName) && resolvedKeys.Contains(fileName!)) continue;

                    string? b64 = null;
                    string? contentType = null;
                    ExtractBinaryFromAttachmentToken(item, out b64, out contentType);
                    if (string.IsNullOrWhiteSpace(b64)) continue;

                    if (string.IsNullOrWhiteSpace(contentType) || string.Equals(contentType, "reference", StringComparison.OrdinalIgnoreCase))
                    {
                        contentType = InferMimeFromFileName(fileName) ?? "application/octet-stream";
                    }

                    try
                    {
                        int comma = b64!.IndexOf(',');
                        string rawB64 = comma >= 0 ? b64.Substring(comma + 1) : b64;
                        byte[] bytes = Convert.FromBase64String(rawB64);
                        if (bytes.Length == 0) continue;

                        string safeName = !string.IsNullOrWhiteSpace(fileName)
                            ? Path.GetFileName(fileName!)
                            : $"teams_{rawMid}{GetExtensionForMime(contentType!)}";
                        if (string.IsNullOrWhiteSpace(safeName))
                        {
                            safeName = $"teams_{rawMid}{GetExtensionForMime(contentType!)}";
                        }

                        await using var ms = new MemoryStream(bytes);
                        var (_, url) = await proxy.SaveUploadAsync(ms, safeName, contentType!, ct, persistent: false).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(url)) continue;

                        if (contentType!.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        {
                            media.Add(new HubSegmentDto { Type = "image", Url = url, MimeType = contentType });
                        }
                        else
                        {
                            var sep = url.Contains('?') ? "&" : "?";
                            media.Add(new HubSegmentDto
                            {
                                Type = "file",
                                Url = $"{url}{sep}name={Uri.EscapeDataString(safeName)}",
                                FileName = safeName,
                                FileSize = bytes.Length,
                                MimeType = contentType
                            });
                        }

                        if (!string.IsNullOrWhiteSpace(attId)) resolvedKeys.Add(attId!);
                        if (!string.IsNullOrWhiteSpace(fileName)) resolvedKeys.Add(fileName!);
                    }
                    catch
                    {
                        // Skip malformed attachment payloads
                    }
                }
            }

            await ProcessArrayAsync(attachmentContents).ConfigureAwait(false);
            await ProcessArrayAsync(attachments).ConfigureAwait(false);
            return (media, resolvedKeys);
        }

        private static void ExtractBinaryFromAttachmentToken(JObject item, out string? b64, out string? contentType)
        {
            b64 = item["contentBytes"]?.Value<string>() ?? item["$content"]?.Value<string>();
            contentType = item["$content-type"]?.Value<string>() ?? item["contentType"]?.Value<string>();

            if (string.IsNullOrWhiteSpace(b64) && item["content"] is JObject contentObj)
            {
                b64 = contentObj["$content"]?.Value<string>() ?? contentObj["contentBytes"]?.Value<string>();
                string? nestedMime = contentObj["$content-type"]?.Value<string>() ?? contentObj["contentType"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(nestedMime))
                {
                    contentType = nestedMime;
                }
            }

            if (string.IsNullOrWhiteSpace(b64) && item["body"] is JObject bodyObj)
            {
                b64 = bodyObj["$content"]?.Value<string>() ?? bodyObj["contentBytes"]?.Value<string>();
                string? bodyMime = bodyObj["$content-type"]?.Value<string>() ?? bodyObj["contentType"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(bodyMime))
                {
                    contentType = bodyMime;
                }
            }
        }

        private static string? InferMimeFromFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            return Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".pdf" => "application/pdf",
                ".txt" => "text/plain",
                ".zip" => "application/zip",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".xls" => "application/vnd.ms-excel",
                ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                ".ppt" => "application/vnd.ms-powerpoint",
                ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                _ => null
            };
        }

        private static string GetExtensionForMime(string mime)
        {
            if (mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || mime.Contains("jpg", StringComparison.OrdinalIgnoreCase)) return ".jpg";
            if (mime.Contains("gif", StringComparison.OrdinalIgnoreCase)) return ".gif";
            if (mime.Contains("webp", StringComparison.OrdinalIgnoreCase)) return ".webp";
            if (mime.Contains("bmp", StringComparison.OrdinalIgnoreCase)) return ".bmp";
            if (mime.Contains("png", StringComparison.OrdinalIgnoreCase)) return ".png";
            if (mime.Contains("pdf", StringComparison.OrdinalIgnoreCase)) return ".pdf";
            return ".bin";
        }

        private async Task<List<HubSegmentDto>> ExtractHostedContentImagesAsync(JArray? hostedContents, string rawMid, CancellationToken ct)
        {
            var result = new List<HubSegmentDto>();
            if (hostedContents == null || hostedContents.Count == 0 || _mediaStore is not MediaProxyService proxy)
            {
                return result;
            }

            foreach (var item in hostedContents)
            {
                string? b64 = item["contentBytes"]?.Value<string>() ?? item["$content"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(b64)) continue;
                string contentType = item["contentType"]?.Value<string>() ?? item["$content-type"]?.Value<string>() ?? "image/png";
                bool isExplicitImage = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                bool isOctetStream = contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase);
                if (!isExplicitImage && !isOctetStream) continue;

                try
                {
                    int comma = b64.IndexOf(',');
                    string rawB64 = comma >= 0 ? b64.Substring(comma + 1) : b64;
                    byte[] bytes = Convert.FromBase64String(rawB64);
                    if (bytes.Length == 0) continue;

                    string? sniffedMime = SniffImageMimeType(bytes);
                    if (!isExplicitImage && sniffedMime == null) continue;
                    if (sniffedMime != null) contentType = sniffedMime;

                    string ext = contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || contentType.Contains("jpg", StringComparison.OrdinalIgnoreCase)
                        ? ".jpg"
                        : (contentType.Contains("gif", StringComparison.OrdinalIgnoreCase)
                            ? ".gif"
                            : (contentType.Contains("webp", StringComparison.OrdinalIgnoreCase) ? ".webp" : ".png"));
                    await using var ms = new MemoryStream(bytes);
                    var (_, url) = await proxy.SaveUploadAsync(ms, $"teams_{rawMid}{ext}", contentType, ct, persistent: false).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        result.Add(new HubSegmentDto { Type = "image", Url = url, MimeType = contentType });
                    }
                }
                catch
                {
                    // Skip malformed inline image payloads
                }
            }

            return result;
        }

        private static readonly Regex ImageAttachmentPlaceholderRegex = new(
            @"\s*\[attachment:\s*[^\]]+?\.(?:png|jpe?g|gif|webp|bmp)\]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string StripLoadedImagePlaceholders(string text, int loadedImageCount)
        {
            if (loadedImageCount <= 0 || string.IsNullOrWhiteSpace(text)) return text;
            string trimmed = text.Trim();
            if (string.Equals(trimmed, "[image]", StringComparison.OrdinalIgnoreCase)) return string.Empty;
            string cleaned = ImageAttachmentPlaceholderRegex.Replace(text, string.Empty).Trim();
            if (string.Equals(cleaned, "[image]", StringComparison.OrdinalIgnoreCase)) return string.Empty;
            return cleaned;
        }

        private static string? SniffImageMimeType(byte[] bytes)
        {
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return "image/png";
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return "image/jpeg";
            if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
                return "image/gif";
            if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
                && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                return "image/webp";
            if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
                return "image/bmp";
            return null;
        }

        public static JObject BuildGraphBody(IReadOnlyList<HubSegmentDto> segments)
        {
            var html = new StringBuilder();
            var hostedContents = new JArray();
            int idx = 1;

            foreach (var seg in segments)
            {
                if (seg.Type == "text")
                {
                    html.Append(WebUtility.HtmlEncode(seg.Text ?? string.Empty));
                }
                else if (seg.Type == "face")
                {
                    string rawFace = !string.IsNullOrEmpty(seg.TargetId) ? seg.TargetId : (seg.Text ?? string.Empty);
                    if (int.TryParse(rawFace, out int faceId))
                    {
                        html.Append(WebUtility.HtmlEncode(MapQqFaceToEmoji(faceId)));
                    }
                    else if (!string.IsNullOrEmpty(rawFace))
                    {
                        html.Append(WebUtility.HtmlEncode(rawFace));
                    }
                    else
                    {
                        html.Append("[表情]");
                    }
                }
                else if (seg.Type == "image" && !string.IsNullOrEmpty(seg.Url))
                {
                    string cid = idx.ToString();
                    idx++;
                    html.Append($"<img src=\"../hostedContents/{cid}/$value\" style=\"vertical-align:bottom;\">");
                    hostedContents.Add(new JObject
                    {
                        ["@microsoft.graph.temporaryId"] = cid,
                        ["contentBytes"] = seg.Url,
                        ["contentType"] = seg.MimeType ?? "image/png"
                    });
                }
            }

            var body = new JObject
            {
                ["body"] = new JObject
                {
                    ["contentType"] = "html",
                    ["content"] = html.ToString()
                }
            };

            if (hostedContents.Count > 0)
            {
                body["hostedContents"] = hostedContents;
            }

            return body;
        }

        private static bool IsTeamsSupportedImageMime(string mime)
        {
            return string.Equals(mime, "image/png", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mime, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mime, "image/gif", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<(byte[] Data, string Mime)> NormalizeTeamsImageAsync(byte[] data, string mime, CancellationToken ct)
        {
            if (data == null || data.Length == 0) return (data ?? Array.Empty<byte>(), "image/png");
            if (IsTeamsSupportedImageMime(mime) && !(data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M'))
            {
                return (data, mime);
            }

            // Teams Graph API rejects BMP/WebP hostedContents; convert to PNG via ffmpeg.
            var tmpIn = Path.Combine(Path.GetTempPath(), $"anna_tms_in_{Guid.NewGuid():N}");
            var tmpOut = Path.Combine(Path.GetTempPath(), $"anna_tms_out_{Guid.NewGuid():N}.png");
            try
            {
                await File.WriteAllBytesAsync(tmpIn, data, ct).ConfigureAwait(false);
                var psi = new ProcessStartInfo("ffmpeg")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(tmpIn);
                psi.ArgumentList.Add("-frames:v");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add(tmpOut);
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    if (proc.ExitCode == 0 && File.Exists(tmpOut))
                    {
                        var pngBytes = await File.ReadAllBytesAsync(tmpOut, ct).ConfigureAwait(false);
                        if (pngBytes.Length > 0) return (pngBytes, "image/png");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Teams] image normalize to PNG failed: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tmpIn)) File.Delete(tmpIn); } catch { }
                try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
            }
            return (data, IsTeamsSupportedImageMime(mime) ? mime : "image/png");
        }

        private async Task<JObject> BuildGraphBodyAsync(IReadOnlyList<HubSegmentDto> segments, CancellationToken ct)
        {
            var resolved = new List<HubSegmentDto>(segments.Count);
            foreach (var seg in segments)
            {
                if (seg == null) continue;
                bool isFileSegment = string.Equals(seg.Type, "file", StringComparison.OrdinalIgnoreCase);
                string? inferredFileMime = isFileSegment ? (seg.MimeType ?? InferMimeFromFileName(seg.FileName) ?? InferMimeFromFileName(seg.Url)) : null;
                bool isImageFileSegment = isFileSegment && !string.IsNullOrWhiteSpace(inferredFileMime) && inferredFileMime!.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

                if (string.Equals(seg.Type, "image", StringComparison.OrdinalIgnoreCase) || isImageFileSegment)
                {
                    var resolveTarget = isImageFileSegment
                        ? new HubSegmentDto
                        {
                            Type = "image",
                            Url = seg.Url,
                            FileId = seg.FileId,
                            FileName = seg.FileName,
                            MimeType = inferredFileMime
                        }
                        : seg;
                    var resolution = await LocalOutgoingMediaResolver.ResolveAsync(resolveTarget, _mediaStore, ct: ct).ConfigureAwait(false);
                    if (resolution.Kind is OutgoingMediaKind.LocalBytes or OutgoingMediaKind.Base64Bytes && resolution.Media != null)
                    {
                        var (imgBytes, imgMime) = await NormalizeTeamsImageAsync(resolution.Media.Data, resolution.Media.MimeType ?? inferredFileMime ?? seg.MimeType ?? "image/png", ct).ConfigureAwait(false);
                        resolved.Add(new HubSegmentDto
                        {
                            Type = "image",
                            Url = Convert.ToBase64String(imgBytes),
                            MimeType = imgMime
                        });
                        continue;
                    }

                    if (resolution.Kind == OutgoingMediaKind.RemoteUrl && !string.IsNullOrEmpty(resolution.RawValue))
                    {
                        try
                        {
                            using var resp = await _httpClient.GetAsync(resolution.RawValue, ct).ConfigureAwait(false);
                            if (resp.IsSuccessStatusCode)
                            {
                                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                                string mime = resp.Content.Headers.ContentType?.MediaType ?? inferredFileMime ?? seg.MimeType ?? "image/png";
                                var (imgBytes, imgMime) = await NormalizeTeamsImageAsync(bytes, mime, ct).ConfigureAwait(false);
                                resolved.Add(new HubSegmentDto
                                {
                                    Type = "image",
                                    Url = Convert.ToBase64String(imgBytes),
                                    MimeType = imgMime
                                });
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[Teams] failed downloading outgoing image: {ex.Message}");
                        }

                        resolved.Add(new HubSegmentDto { Type = "text", Text = isImageFileSegment && !string.IsNullOrWhiteSpace(seg.FileName) ? $"[圖片: {seg.FileName}]" : "[圖片]" });
                        continue;
                    }

                    if (isImageFileSegment)
                    {
                        resolved.Add(new HubSegmentDto { Type = "text", Text = !string.IsNullOrWhiteSpace(seg.FileName) ? $"[圖片: {seg.FileName}]" : "[圖片]" });
                        continue;
                    }
                }
                else if (isFileSegment)
                {
                    var label = !string.IsNullOrWhiteSpace(seg.FileName) ? $"[檔案: {seg.FileName}]" : "[檔案]";
                    resolved.Add(new HubSegmentDto { Type = "text", Text = label });
                    continue;
                }

                resolved.Add(seg);
            }

            return BuildGraphBody(resolved);
        }

        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Teams] poll error: {ex.Message}");
                }

                try
                {
                    await Task.Delay(_useRclone ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public async Task PollOnceAsync(CancellationToken ct = default)
        {
            if (!await _pollLock.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                string? rawChats = await ReadBridgeTextAsync("chats.json", ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(rawChats))
                {
                    return;
                }

                JToken parsedChats;
                try
                {
                    parsedChats = DecodeBomJson(rawChats);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Teams] failed parsing chats.json: {ex.Message}");
                    return;
                }

                JArray? chatList = parsedChats is JObject obj ? obj["value"] as JArray : parsedChats as JArray;
                if (chatList == null || chatList.Count == 0)
                {
                    return;
                }

                if (string.IsNullOrEmpty(SelfId))
                {
                    string? detected = DetectSelfAadFromChatIds(chatList.Select(c => c["id"]?.ToString() ?? string.Empty));
                    if (!string.IsNullOrEmpty(detected))
                    {
                        SelfId = $"teams:{detected}";
                        Console.WriteLine($"[Teams] auto-detected self AAD id: {detected}");
                    }
                }

                bool anyAvatarUpdated = await SyncAvatarsFromBridgeAsync(ct).ConfigureAwait(false);
                var modtimes = await ListBridgeModtimesAsync("msgs", ct).ConfigureAwait(false);
                var contacts = new List<HubContactDto>();
                var groups = new List<HubGroupDto>();
                int newMsgCount = 0;

                foreach (var token in chatList)
                {
                    if (token is not JObject c) continue;
                    string? nativeChatId = c["id"]?.ToString();
                    if (string.IsNullOrWhiteSpace(nativeChatId)) continue;

                    string chatId = $"teams:{nativeChatId}";
                    string chatTypeRaw = c["chatType"]?.ToString() ?? "group";
                    bool isOneOnOne = string.Equals(chatTypeRaw, "oneOnOne", StringComparison.OrdinalIgnoreCase);
                    string topic = (c["topic"]?.ToString() ?? string.Empty).Trim();

                    var previewObj = c["lastMessagePreview"] as JObject;
                    var previewUser = ExtractUserObject(previewObj);
                    string previewName = previewUser?["displayName"]?.ToString() ?? string.Empty;

                    if (!string.IsNullOrEmpty(topic))
                    {
                        _chatTitles[chatId] = topic;
                    }
                    else if (isOneOnOne && !string.IsNullOrEmpty(previewName) && !IsSelfUser(previewUser))
                    {
                        _chatTitles[chatId] = previewName;
                    }
                    else if (!_chatTitles.ContainsKey(chatId))
                    {
                        _chatTitles[chatId] = $"Teams {chatTypeRaw}";
                    }

                    var msgs = new List<JObject>();
                    string fname = SafeChatFileName(nativeChatId);
                    bool unchangedFile = false;
                    if (modtimes.TryGetValue(fname, out string? remoteMod))
                    {
                        if (!string.IsNullOrEmpty(remoteMod) &&
                            _msgModtimes.TryGetValue(fname, out string? cachedMod) &&
                            cachedMod == remoteMod &&
                            _initialized)
                        {
                            unchangedFile = true;
                        }
                        else
                        {
                            string? rawMsgs = await ReadBridgeTextAsync($"msgs/{fname}", ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(rawMsgs))
                            {
                                try
                                {
                                    var mtoken = DecodeBomJson(rawMsgs);
                                    var marr = mtoken is JObject mobj ? mobj["value"] as JArray : mtoken as JArray;
                                    if (marr != null)
                                    {
                                        foreach (var mi in marr)
                                        {
                                            if (mi is JObject mo) msgs.Add(mo);
                                        }
                                        if (!string.IsNullOrEmpty(remoteMod))
                                        {
                                            _msgModtimes[fname] = remoteMod;
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                    }

                    if (!unchangedFile && msgs.Count == 0 && previewObj != null && !string.IsNullOrEmpty(previewObj["id"]?.ToString()))
                    {
                        msgs.Add(previewObj);
                    }

                    var sortedMsgs = msgs
                        .OrderBy(m => m["createdDateTime"]?.ToString() ?? string.Empty, StringComparer.Ordinal)
                        .ToList();

                    if (isOneOnOne && (_chatTitles[chatId].StartsWith("Teams ", StringComparison.Ordinal) || _selfNames.Contains(_chatTitles[chatId])))
                    {
                        for (int i = sortedMsgs.Count - 1; i >= 0; i--)
                        {
                            var u = ExtractUserObject(sortedMsgs[i]);
                            string dn = u?["displayName"]?.ToString() ?? string.Empty;
                            if (!string.IsNullOrEmpty(dn) && !IsSelfUser(u))
                            {
                                _chatTitles[chatId] = dn;
                                break;
                            }
                        }
                    }

                    string title = _chatTitles[chatId];
                    HubMessageDto? latestMsg = null;
                    int chatNewMsgs = 0;

                    foreach (var mo in sortedMsgs)
                    {
                        string rawMid = mo["id"]?.ToString() ?? string.Empty;
                        if (string.IsNullOrEmpty(rawMid)) continue;

                        var user = ExtractUserObject(mo);
                        string senderName = user?["displayName"]?.ToString() ?? "Teams User";
                        string senderAad = user?["id"]?.ToString() ?? senderName;
                        bool isSelf = IsSelfUser(user);
                        if (isSelf && !string.IsNullOrWhiteSpace(senderName))
                        {
                            _selfNames.Add(senderName);
                            if (string.IsNullOrEmpty(SelfDisplayName)) SelfDisplayName = senderName;
                        }

                        var bodyObj = mo["body"] as JObject;
                        string bodyHtml = bodyObj?["content"]?.ToString() ?? string.Empty;
                        var segments = new List<HubSegmentDto>();
                        var imageSegments = await ExtractHostedContentImagesAsync(mo["hostedContents"] as JArray, rawMid, ct).ConfigureAwait(false);
                        var (attMedia, resolvedAttKeys) = await ExtractAttachmentMediaAsync(
                            mo["attachments"] as JArray,
                            mo["attachmentContents"] as JArray,
                            rawMid,
                            ct).ConfigureAwait(false);
                        if (attMedia.Count > 0) imageSegments.AddRange(attMedia);
                        var (pendingFiles, handledAttKeys) = ExtractPendingReferenceFileSegments(
                            mo["attachments"] as JArray,
                            resolvedAttKeys,
                            chatId,
                            rawMid);
                        string text = ExtractTeamsText(bodyHtml, mo["attachments"] as JArray, handledAttKeys);
                        text = StripLoadedImagePlaceholders(text, imageSegments.Count);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            segments.Add(new HubSegmentDto { Type = "text", Text = text });
                        }
                        if (imageSegments.Count > 0)
                        {
                            segments.AddRange(imageSegments);
                        }
                        if (pendingFiles.Count > 0)
                        {
                            segments.AddRange(pendingFiles);
                        }
                        if (segments.Count == 0 || ShouldSkipTeamsSystemMessage(mo, bodyHtml, segments))
                        {
                            var sysLabel = FormatTeamsSystemEvent(mo);
                            if (string.IsNullOrEmpty(sysLabel)) continue;
                            segments.Clear();
                            segments.Add(new HubSegmentDto { Type = "text", Text = sysLabel });
                            senderName = "系統";
                            senderAad = "system";
                            isSelf = false;
                        }
                        long tsMs = ParseIsoMs(mo["createdDateTime"]?.ToString());

                        var dto = new HubMessageDto
                        {
                            Platform = Platform,
                            ChatId = chatId,
                            MessageId = $"teams:{rawMid}",
                            SenderId = $"teams:{senderAad}",
                            SenderName = senderName,
                            SenderAvatarUrl = GetTeamsAvatarUrl(senderAad),
                            Timestamp = tsMs,
                            IsOutgoing = isSelf,
                            Segments = segments
                        };

                        if (latestMsg == null || dto.Timestamp >= latestMsg.Timestamp)
                        {
                            latestMsg = dto;
                        }

                        string seenKey = $"{nativeChatId}:{rawMid}";
                        bool hasImages = imageSegments.Count > 0;
                        bool isNewMsg = _seenMessageKeys.Add(seenKey);
                        bool isNewImageUpgrade = hasImages && _seenMessageKeys.Add(seenKey + ":img");
                        if (isNewMsg || isNewImageUpgrade)
                        {
                            if (!_initialized)
                            {
                                await _repository.UpsertMessageAsync(dto, ct).ConfigureAwait(false);
                            }
                            else if (isNewMsg)
                            {
                                // Defer DB upsert to HubRouterService so outcome.Inserted stays true
                                // for WebSocket broadcast and WebPush notifications.
                                EventReceived?.Invoke(this, new HubAdapterEvent
                                {
                                    Platform = Platform,
                                    Event = "message.created",
                                    Timestamp = dto.Timestamp,
                                    Data = JToken.FromObject(dto)
                                });
                                newMsgCount++;
                                chatNewMsgs++;
                            }
                            else if (isNewImageUpgrade)
                            {
                                EventReceived?.Invoke(this, new HubAdapterEvent
                                {
                                    Platform = Platform,
                                    Event = "message.updated",
                                    Timestamp = dto.Timestamp,
                                    Data = JToken.FromObject(dto)
                                });
                            }
                        }
                    }

                    if (latestMsg != null && (!_initialized || chatNewMsgs > 0 || anyAvatarUpdated))
                    {
                        string preview = BuildTeamsPreviewText(latestMsg.Segments);
                        if (!isOneOnOne && !string.IsNullOrWhiteSpace(preview) && !string.IsNullOrWhiteSpace(latestMsg.SenderName))
                        {
                            preview = $"{latestMsg.SenderName}: {preview}";
                        }

                        string peerAad = isOneOnOne ? ExtractPeerAadId(nativeChatId, previewUser?["id"]?.ToString()) : string.Empty;
                        string chatAvatarUrl = isOneOnOne ? GetTeamsAvatarUrl(peerAad) : string.Empty;
                        var chatDto = new HubChatDto
                        {
                            Platform = Platform,
                            ChatId = chatId,
                            ChatType = isOneOnOne ? "private" : "group",
                            Title = title,
                            AvatarUrl = chatAvatarUrl,
                            LastMessageId = latestMsg.MessageId,
                            LastMessagePreview = preview,
                            LastMessageTime = latestMsg.Timestamp
                        };
                        await _repository.UpsertChatAsync(chatDto, ct).ConfigureAwait(false);
                        if (_initialized)
                        {
                            EventReceived?.Invoke(this, new HubAdapterEvent
                            {
                                Platform = Platform,
                                Event = "chat.updated",
                                Timestamp = latestMsg.Timestamp,
                                Data = JToken.FromObject(chatDto)
                            });
                        }
                    }

                    if (isOneOnOne)
                    {
                        string peerAad = ExtractPeerAadId(nativeChatId, previewUser?["id"]?.ToString());
                        contacts.Add(new HubContactDto
                        {
                            Platform = Platform,
                            UserId = chatId,
                            DisplayName = title,
                            AvatarUrl = GetTeamsAvatarUrl(peerAad),
                            CategoryName = "MS-Teams",
                            CategoryOrder = 999
                        });
                    }
                    else
                    {
                        groups.Add(new HubGroupDto
                        {
                            Platform = Platform,
                            GroupId = chatId,
                            Name = title
                        });
                    }
                }

                if (contacts.Count > 0) await _repository.UpsertContactsAsync(Platform, contacts, ct).ConfigureAwait(false);
                if (groups.Count > 0) await _repository.UpsertGroupsAsync(Platform, groups, ct).ConfigureAwait(false);

                if (!_initialized)
                {
                    _initialized = true;
                    Console.WriteLine($"[Teams] initial sync complete: {chatList.Count} chats ({contacts.Count} 1:1, {groups.Count} groups)");
                }
                else if (newMsgCount > 0)
                {
                    Console.WriteLine($"[Teams] synced {newMsgCount} new messages");
                }
            }
            finally
            {
                _pollLock.Release();
            }
        }

        private string GetTeamsAvatarUrl(string? aadId)
        {
            if (string.IsNullOrWhiteSpace(aadId)) return string.Empty;
            string clean = StripPrefix(aadId).Trim();
            return _avatarUrls.TryGetValue(clean, out var url) ? url : string.Empty;
        }

        private string ExtractPeerAadId(string nativeChatId, string? fallbackId)
        {
            // One-on-one chat IDs look like: 19:{guidA}_{guidB}@unq.gbl.spaces
            if (!string.IsNullOrWhiteSpace(nativeChatId))
            {
                string trimmed = nativeChatId;
                if (trimmed.StartsWith("19:", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed.Substring(3);
                int atIdx = trimmed.IndexOf('@');
                if (atIdx > 0) trimmed = trimmed.Substring(0, atIdx);
                var parts = trimmed.Split('_', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    string selfAad = string.IsNullOrEmpty(SelfId) ? string.Empty : StripPrefix(SelfId).Trim();
                    if (!string.IsNullOrEmpty(selfAad))
                    {
                        if (string.Equals(parts[0], selfAad, StringComparison.OrdinalIgnoreCase)) return parts[1];
                        if (string.Equals(parts[1], selfAad, StringComparison.OrdinalIgnoreCase)) return parts[0];
                    }
                    return parts[0];
                }
            }
            return fallbackId ?? string.Empty;
        }

        private async Task<bool> SyncAvatarsFromBridgeAsync(CancellationToken ct)
        {
            if (_mediaStore is not MediaProxyService proxy) return false;
            var modtimes = await ListBridgeModtimesAsync("avatars", ct).ConfigureAwait(false);
            if (modtimes.Count == 0) return false;
            bool updated = false;

            foreach (var kv in modtimes)
            {
                string fname = kv.Key;
                string remoteMod = kv.Value;
                if (!string.IsNullOrEmpty(remoteMod) &&
                    _avatarModtimes.TryGetValue(fname, out var cachedMod) &&
                    cachedMod == remoteMod)
                {
                    continue;
                }

                string ext = Path.GetExtension(fname).ToLowerInvariant();
                if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".json") continue;
                string aadId = Path.GetFileNameWithoutExtension(fname);
                if (string.IsNullOrWhiteSpace(aadId)) continue;

                try
                {
                    byte[]? bytes = null;
                    string mime = "image/jpeg";
                    if (ext == ".json")
                    {
                        string? raw = await ReadBridgeTextAsync($"avatars/{fname}", ct).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        var tok = DecodeBomJson(raw);
                        string? b64 = tok?["contentBytes"]?.Value<string>() ?? tok?["$content"]?.Value<string>();
                        mime = tok?["contentType"]?.Value<string>() ?? tok?["$content-type"]?.Value<string>() ?? "image/jpeg";
                        if (string.IsNullOrWhiteSpace(b64)) continue;
                        int comma = b64.IndexOf(',');
                        bytes = Convert.FromBase64String(comma >= 0 ? b64.Substring(comma + 1) : b64);
                    }
                    else
                    {
                        string localPath = Path.Combine(_bridgeRoot, "avatars", fname);
                        if (!_useRclone && File.Exists(localPath))
                        {
                            bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            string? tmp = Path.Combine(Path.GetTempPath(), $"teams_av_{Guid.NewGuid():N}{ext}");
                            try
                            {
                                string remote = $"{_bridgeRoot.TrimEnd('/')}/avatars/{fname}";
                                var psi = new ProcessStartInfo("rclone", $"copyto --disable-http2 \"{remote}\" \"{tmp}\"")
                                {
                                    RedirectStandardOutput = true,
                                    RedirectStandardError = true,
                                    UseShellExecute = false
                                };
                                using var p = Process.Start(psi);
                                if (p != null)
                                {
                                    using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
                                    await p.WaitForExitAsync(ct).ConfigureAwait(false);
                                    if (p.ExitCode == 0 && File.Exists(tmp))
                                    {
                                        bytes = await File.ReadAllBytesAsync(tmp, ct).ConfigureAwait(false);
                                    }
                                }
                            }
                            finally
                            {
                                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                            }
                        }
                        mime = ext == ".png" ? "image/png" : "image/jpeg";
                    }

                    if (bytes == null || bytes.Length == 0) continue;
                    await using var ms = new MemoryStream(bytes);
                    var (_, url) = await proxy.SaveUploadAsync(ms, $"avatar_teams_{aadId}{(mime.Contains("png") ? ".png" : ".jpg")}", mime, ct, persistent: true).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        _avatarUrls[aadId] = url;
                        if (!string.IsNullOrEmpty(remoteMod)) _avatarModtimes[fname] = remoteMod;
                        updated = true;
                    }
                }
                catch
                {
                    // Skip unreadable avatar files
                }
            }
            return updated;
        }

        private static string FormatTeamsSystemEvent(JObject mo)
        {
            var detail = mo["eventDetail"] as JObject;
            if (detail == null) return string.Empty;
            var odataType = detail["@odata.type"]?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(odataType)) return string.Empty;

            if (odataType.EndsWith("callStartedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                return "[會議開始]";
            }
            if (odataType.EndsWith("callEndedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                var dur = FormatIsoDuration(detail["callDuration"]?.ToString());
                return string.IsNullOrEmpty(dur) ? "[會議結束]" : $"[會議結束 {dur}]";
            }
            if (odataType.EndsWith("callRecordingEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                var status = detail["callRecordingStatus"]?.ToString() ?? string.Empty;
                if (string.Equals(status, "initial", StringComparison.OrdinalIgnoreCase))
                    return "[開始錄製]";
                if (string.Equals(status, "chunkFinished", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                    return "[錄製已停止]";
                return "[錄製狀態變更]";
            }
            if (odataType.EndsWith("callTranscriptEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                return "[會議逐字稿已就緒]";
            }
            if (odataType.EndsWith("membersAddedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                var names = ExtractEventMemberNames(detail["members"] as JArray);
                return string.IsNullOrEmpty(names) ? "[成員加入]" : $"[成員加入: {names}]";
            }
            if (odataType.EndsWith("membersDeletedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                var names = ExtractEventMemberNames(detail["members"] as JArray);
                return string.IsNullOrEmpty(names) ? "[成員離開]" : $"[成員離開: {names}]";
            }
            if (odataType.EndsWith("chatRenamedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                var newName = detail["chatDisplayName"]?.ToString() ?? string.Empty;
                return string.IsNullOrEmpty(newName) ? "[聊天室已重新命名]" : $"[群名變更: {newName}]";
            }
            if (odataType.EndsWith("messagePinnedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                return "[已置頂訊息]";
            }
            if (odataType.EndsWith("messageUnpinnedEventMessageDetail", StringComparison.OrdinalIgnoreCase))
            {
                return "[已取消置頂]";
            }
            return string.Empty;
        }

        private static string ExtractEventMemberNames(JArray? members)
        {
            if (members == null || members.Count == 0) return string.Empty;
            var list = new List<string>();
            foreach (var m in members)
            {
                var dn = m?["displayName"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(dn)) list.Add(dn);
            }
            if (list.Count == 0) return string.Empty;
            return list.Count <= 2 ? string.Join("、", list) : $"{list[0]}、{list[1]} 等 {list.Count} 人";
        }

        private static string FormatIsoDuration(string? iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return string.Empty;
            try
            {
                var ts = System.Xml.XmlConvert.ToTimeSpan(iso);
                if (ts.TotalSeconds <= 0) return string.Empty;
                return ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"{ts.Minutes}:{ts.Seconds:D2}";
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool ShouldSkipTeamsSystemMessage(JObject mo, string bodyHtml, List<HubSegmentDto> segments)
        {
            if (segments == null || segments.Count == 0) return true;
            var msgType = mo["messageType"]?.ToString() ?? string.Empty;
            var hasEventDetail = mo["eventDetail"] != null && mo["eventDetail"]!.Type != JTokenType.Null;
            var hasSystemTag = !string.IsNullOrEmpty(bodyHtml) &&
                bodyHtml.IndexOf("<systemEventMessage", StringComparison.OrdinalIgnoreCase) >= 0;
            var isNonMessageType = !string.IsNullOrEmpty(msgType) &&
                !string.Equals(msgType, "message", StringComparison.OrdinalIgnoreCase);

            if (hasSystemTag || hasEventDetail || isNonMessageType)
            {
                foreach (var seg in segments)
                {
                    if (!string.Equals(seg.Type, "text", StringComparison.OrdinalIgnoreCase)) return false;
                    var t = (seg.Text ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(t) && !string.Equals(t, "[Empty]", StringComparison.OrdinalIgnoreCase)) return false;
                }
                return true;
            }
            return false;
        }

        private static JObject? ExtractUserObject(JObject? msg)
        {
            var from = msg?["from"] as JObject;
            if (from == null) return null;
            return (from["user"] as JObject) ?? (from["application"] as JObject);
        }

        private bool IsSelfUser(JObject? userObj)
        {
            if (userObj == null) return false;
            string aad = (userObj["id"]?.ToString() ?? string.Empty).Trim();
            string name = (userObj["displayName"]?.ToString() ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(SelfId) &&
                string.Equals(StripPrefix(SelfId), aad, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(name) && _selfNames.Contains(name))
            {
                return true;
            }
            return false;
        }

        private static string SafeChatFileName(string chatId)
            => SafeFileNameRegex.Replace(chatId, "_") + ".json";

        private static long ParseIsoMs(string? iso)
        {
            if (!string.IsNullOrWhiteSpace(iso) &&
                DateTimeOffset.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dto))
            {
                return dto.ToUnixTimeMilliseconds();
            }
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private async Task<string?> ReadBridgeTextAsync(string relPath, CancellationToken ct)
        {
            if (!_useRclone)
            {
                string path = Path.Combine(_bridgeRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path)) return null;
                return await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
            }

            string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{relPath.TrimStart('/')}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "rclone",
                ArgumentList = { "--disable-http2", "cat", remoteTarget },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false
            });
            if (proc == null) return null;

            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    if (!string.IsNullOrWhiteSpace(stderrTask.Result))
                    {
                        Console.WriteLine($"[Teams] rclone cat failed ({remoteTarget}): {stderrTask.Result.Trim()}");
                    }
                    return null;
                }
                return stdoutTask.Result;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                Console.WriteLine($"[Teams] rclone cat timed out ({remoteTarget})");
                return null;
            }
        }

        private async Task<Dictionary<string, string>> ListBridgeModtimesAsync(string relDir, CancellationToken ct)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!_useRclone)
            {
                string dir = Path.Combine(_bridgeRoot, relDir.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(dir)) return result;
                foreach (var file in Directory.GetFiles(dir))
                {
                    result[Path.GetFileName(file)] = File.GetLastWriteTimeUtc(file).Ticks.ToString();
                }
                return result;
            }

            string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{relDir.Trim('/')}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "rclone",
                ArgumentList = { "--disable-http2", "lsf", "--files-only", "--format", "pt", "--separator", "|", remoteTarget },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false
            });
            if (proc == null) return result;

            string stdout;
            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                if (proc.ExitCode != 0) return result;
                stdout = stdoutTask.Result;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                Console.WriteLine($"[Teams] rclone lsf timed out ({remoteTarget})");
                return result;
            }

            foreach (var line in stdout.Split('\n'))
            {
                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                int pipe = trimmed.IndexOf('|');
                if (pipe > 0)
                {
                    result[trimmed.Substring(0, pipe).Trim()] = trimmed.Substring(pipe + 1).Trim();
                }
                else
                {
                    result[trimmed] = string.Empty;
                }
            }
            return result;
        }

        private async Task PollInboxLoopAsync(CancellationToken ct)
        {
            using var wakeSignal = new SemaphoreSlim(0, 1);
            FileSystemWatcher? watcher = null;
            if (!_useRclone)
            {
                try
                {
                    string inboxDir = Path.Combine(_bridgeRoot, "inbox");
                    Directory.CreateDirectory(inboxDir);
                    watcher = new FileSystemWatcher(inboxDir, "*.json")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true
                    };
                    FileSystemEventHandler onFs = (_, _) =>
                    {
                        try { if (wakeSignal.CurrentCount == 0) wakeSignal.Release(); } catch { }
                    };
                    RenamedEventHandler onRenamed = (_, _) =>
                    {
                        try { if (wakeSignal.CurrentCount == 0) wakeSignal.Release(); } catch { }
                    };
                    watcher.Created += onFs;
                    watcher.Changed += onFs;
                    watcher.Renamed += onRenamed;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Teams] inbox FileSystemWatcher unavailable, using 1s poll: {ex.Message}");
                }
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (_useRclone)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        }
                        else
                        {
                            bool signaled = await wakeSignal.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                            if (signaled)
                            {
                                // Brief settle window so SFTP / local writers finish flushing before read.
                                await Task.Delay(80, ct).ConfigureAwait(false);
                            }
                        }

                        if (_initialized)
                        {
                            await PollInboxAsync(ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Teams] inbox poll warning: {ex.Message}");
                    }
                }
            }
            finally
            {
                watcher?.Dispose();
            }
        }

        private async Task PollInboxAsync(CancellationToken ct)
        {
            if (!await _inboxLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
            try
            {
                var files = await ListBridgeModtimesAsync("inbox", ct).ConfigureAwait(false);
                if (files.Count == 0) return;

                foreach (var fname in files.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!fname.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    lock (_pendingInboxDeletes)
                    {
                        if (_pendingInboxDeletes.Contains(fname)) continue;
                    }
                    string? raw = await ReadBridgeTextAsync($"inbox/{fname}", ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        // Skip empty/in-flight files (e.g., SFTP upload still writing) without deleting.
                        continue;
                    }

                    JToken tok;
                    try
                    {
                        tok = DecodeBomJson(raw);
                    }
                    catch
                    {
                        // Incomplete JSON while writer is flushing; retry on next tick.
                        continue;
                    }
                    {
                        var items = new List<JObject>();
                        if (tok is JObject obj)
                        {
                            if (obj["value"] is JArray arr)
                            {
                                foreach (var el in arr) if (el is JObject mo) items.Add(mo);
                            }
                            else
                            {
                                items.Add(obj);
                            }
                        }
                        else if (tok is JArray rawArr)
                        {
                            foreach (var el in rawArr) if (el is JObject mo) items.Add(mo);
                        }

                        foreach (var mo in items)
                        {
                            string nativeChatId = mo["chatId"]?.ToString() ?? string.Empty;
                            string rawMid = mo["id"]?.ToString() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(nativeChatId) || string.IsNullOrWhiteSpace(rawMid)) continue;

                            string chatId = $"teams:{nativeChatId}";
                            bool isOneOnOne = nativeChatId.Contains("@unq.gbl.spaces", StringComparison.OrdinalIgnoreCase);
                            var user = ExtractUserObject(mo);
                            string senderName = user?["displayName"]?.ToString() ?? "Teams User";
                            string senderAad = user?["id"]?.ToString() ?? senderName;
                            bool isSelf = IsSelfUser(user);
                            if (isSelf && !string.IsNullOrWhiteSpace(senderName)) _selfNames.Add(senderName);

                            var bodyObj = mo["body"] as JObject;
                            string bodyHtml = bodyObj?["content"]?.ToString() ?? string.Empty;
                            var segments = new List<HubSegmentDto>();
                            var imageSegments = await ExtractHostedContentImagesAsync(mo["hostedContents"] as JArray, rawMid, ct).ConfigureAwait(false);
                            var (attMedia, resolvedAttKeys) = await ExtractAttachmentMediaAsync(
                                mo["attachments"] as JArray,
                                mo["attachmentContents"] as JArray,
                                rawMid,
                                ct).ConfigureAwait(false);
                            if (attMedia.Count > 0) imageSegments.AddRange(attMedia);
                            var (pendingFiles, handledAttKeys) = ExtractPendingReferenceFileSegments(
                                mo["attachments"] as JArray,
                                resolvedAttKeys,
                                chatId,
                                rawMid);
                            string text = ExtractTeamsText(bodyHtml, mo["attachments"] as JArray, handledAttKeys);
                            text = StripLoadedImagePlaceholders(text, imageSegments.Count);
                            if (!string.IsNullOrWhiteSpace(text)) segments.Add(new HubSegmentDto { Type = "text", Text = text });
                            if (imageSegments.Count > 0) segments.AddRange(imageSegments);
                            if (pendingFiles.Count > 0) segments.AddRange(pendingFiles);
                            if (segments.Count == 0 || ShouldSkipTeamsSystemMessage(mo, bodyHtml, segments))
                            {
                                var sysLabel = FormatTeamsSystemEvent(mo);
                                if (string.IsNullOrEmpty(sysLabel)) continue;
                                segments.Clear();
                                segments.Add(new HubSegmentDto { Type = "text", Text = sysLabel });
                                senderName = "系統";
                                senderAad = "system";
                                isSelf = false;
                            }
                            long tsMs = ParseIsoMs(mo["createdDateTime"]?.ToString());

                            var dto = new HubMessageDto
                            {
                                Platform = Platform,
                                ChatId = chatId,
                                MessageId = $"teams:{rawMid}",
                                SenderId = $"teams:{senderAad}",
                                SenderName = senderName,
                                SenderAvatarUrl = GetTeamsAvatarUrl(senderAad),
                                Timestamp = tsMs,
                                IsOutgoing = isSelf,
                                Segments = segments
                            };

                            string seenKey = $"{nativeChatId}:{rawMid}";
                            bool isNewMsg = _seenMessageKeys.Add(seenKey);
                            bool isNewImageUpgrade = imageSegments.Count > 0 && _seenMessageKeys.Add(seenKey + ":img");
                            if (isNewMsg || isNewImageUpgrade)
                            {
                                if (isNewMsg)
                                {
                                    // Defer DB upsert to HubRouterService so outcome.Inserted stays true
                                    // for WebSocket broadcast and WebPush notifications.
                                    EventReceived?.Invoke(this, new HubAdapterEvent
                                    {
                                        Platform = Platform,
                                        Event = "message.created",
                                        Timestamp = dto.Timestamp,
                                        Data = JToken.FromObject(dto)
                                    });

                                    string title = _chatTitles.TryGetValue(chatId, out var ctTitle)
                                        ? ctTitle
                                        : (isOneOnOne && !isSelf ? senderName : chatId);
                                    string preview = BuildTeamsPreviewText(dto.Segments);
                                    if (!isOneOnOne && !string.IsNullOrWhiteSpace(preview) && !string.IsNullOrWhiteSpace(senderName))
                                    {
                                        preview = $"{senderName}: {preview}";
                                    }
                                    string peerAad = isOneOnOne ? ExtractPeerAadId(nativeChatId, user?["id"]?.ToString()) : string.Empty;
                                    var chatDto = new HubChatDto
                                    {
                                        Platform = Platform,
                                        ChatId = chatId,
                                        ChatType = isOneOnOne ? "private" : "group",
                                        Title = title,
                                        AvatarUrl = isOneOnOne ? GetTeamsAvatarUrl(peerAad) : string.Empty,
                                        LastMessageId = dto.MessageId,
                                        LastMessagePreview = preview,
                                        LastMessageTime = dto.Timestamp
                                    };
                                    await _repository.UpsertChatAsync(chatDto, ct).ConfigureAwait(false);
                                    EventReceived?.Invoke(this, new HubAdapterEvent
                                    {
                                        Platform = Platform,
                                        Event = "chat.updated",
                                        Timestamp = dto.Timestamp,
                                        Data = JToken.FromObject(chatDto)
                                    });
                                }
                                else if (isNewImageUpgrade)
                                {
                                    EventReceived?.Invoke(this, new HubAdapterEvent
                                    {
                                        Platform = Platform,
                                        Event = "message.updated",
                                        Timestamp = dto.Timestamp,
                                        Data = JToken.FromObject(dto)
                                    });
                                }
                            }
                        }
                    }

                    if (!_useRclone)
                    {
                        bool scheduled = false;
                        lock (_pendingInboxDeletes)
                        {
                            scheduled = _pendingInboxDeletes.Add(fname);
                        }
                        if (scheduled)
                        {
                            string delName = fname;
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                                    await DeleteBridgeFileAsync("inbox", delName, ct).ConfigureAwait(false);
                                }
                                catch { }
                                finally
                                {
                                    lock (_pendingInboxDeletes) { _pendingInboxDeletes.Remove(delName); }
                                }
                            }, ct);
                        }
                    }
                    else
                    {
                        await DeleteBridgeFileAsync("inbox", fname, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _inboxLock.Release();
            }
        }

        private async Task DeleteBridgeFileAsync(string subDir, string fileName, CancellationToken ct)
        {
            if (!_useRclone)
            {
                string path = Path.Combine(_bridgeRoot, subDir, fileName);
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                return;
            }

            string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{subDir}/{fileName}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "rclone",
                ArgumentList = { "--disable-http2", "deletefile", remoteTarget },
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            });
            if (proc != null)
            {
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    try { proc.Kill(true); } catch { }
                }
            }
        }

        private async Task<bool> BridgeFileExistsAsync(string relPath, CancellationToken ct)
        {
            if (!_useRclone)
            {
                return File.Exists(Path.Combine(_bridgeRoot, relPath));
            }
            string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{relPath.TrimStart('/')}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "rclone",
                ArgumentList = { "--disable-http2", "lsf", remoteTarget },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (proc == null) return false;
            try
            {
                string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout);
            }
            catch
            {
                try { proc.Kill(true); } catch { }
                return false;
            }
        }

        private async Task<byte[]?> ReadBridgeBytesAsync(string relPath, CancellationToken ct)
        {
            if (!_useRclone)
            {
                string full = Path.Combine(_bridgeRoot, relPath);
                if (!File.Exists(full)) return null;
                try { return await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false); } catch { return null; }
            }
            string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{relPath.TrimStart('/')}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "rclone",
                ArgumentList = { "--disable-http2", "cat", remoteTarget },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            if (proc == null) return null;
            try
            {
                using var ms = new MemoryStream();
                await proc.StandardOutput.BaseStream.CopyToAsync(ms, timeoutCts.Token).ConfigureAwait(false);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                return proc.ExitCode == 0 && ms.Length > 0 ? ms.ToArray() : null;
            }
            catch
            {
                try { proc.Kill(true); } catch { }
                return null;
            }
        }

        private async Task PostWebhookAsync(string webhookUrl, string json, string label, CancellationToken ct)
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var content = new StringContent(json, utf8NoBom, "application/json");
            using var resp = await _httpClient.PostAsync(webhookUrl, content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = string.Empty;
                try { body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
                string host = Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri) ? uri.Host : "webhook";
                throw new InvalidOperationException(
                    $"[Teams] webhook {label} failed ({host}): HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}{(string.IsNullOrWhiteSpace(body) ? string.Empty : " - " + body)}");
            }
        }

        private async Task WriteBridgeFileAsync(string subDir, string fileName, string content, CancellationToken ct)
        {
            // Power Automate json() parser rejects UTF-8 BOM (0xEF 0xBB 0xBF); always emit BOM-less UTF-8.
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            if (!_useRclone)
            {
                string dir = Path.Combine(_bridgeRoot, subDir);
                Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, utf8NoBom, ct).ConfigureAwait(false);
                return;
            }

            string tempFile = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(tempFile, content, utf8NoBom, ct).ConfigureAwait(false);
                string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{subDir}/{fileName}";
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "rclone",
                    ArgumentList = { "--disable-http2", "copyto", tempFile, remoteTarget },
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                });
                if (proc != null)
                {
                    try
                    {
                        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                        await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                        if (proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderrTask.Result))
                        {
                            Console.WriteLine($"[Teams] rclone copyto failed ({remoteTarget}): {stderrTask.Result.Trim()}");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        Console.WriteLine($"[Teams] rclone copyto timed out ({remoteTarget})");
                    }
                }
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        private static string StripPrefix(string id)
            => id.StartsWith("teams:", StringComparison.OrdinalIgnoreCase) ? id.Substring("teams:".Length) : id;
    }
}
