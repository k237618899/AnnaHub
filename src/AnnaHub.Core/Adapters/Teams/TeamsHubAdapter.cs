using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Storage;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Adapters.Teams
{
    public sealed class TeamsHubAdapter : IPlatformAdapter
    {
        private static readonly Regex EmojiTagRegex = new(@"<emoji[^>]*?(?:alt=""([^""]*)""|title=""([^""]*)"")[^>]*?>.*?</emoji>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex ImgTagRegex = new(@"<img[^>]*?(?:alt=""([^""]*)""|src=""([^""]*)"")[^>]*?/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex OneOnOneChatRegex = new(@"^19:([0-9a-fA-F-]{36})_([0-9a-fA-F-]{36})@unq\.gbl\.spaces$", RegexOptions.Compiled);

        private static readonly Dictionary<int, string> QqFaceEmojiMap = new()
        {
            [0] = "😮",
            [1] = "😖",
            [2] = "😍",
            [4] = "😎",
            [5] = "😭",
            [6] = "😳",
            [12] = "调皮😜",
            [13] = "😁",
            [14] = "🙂",
            [21] = "😄",
            [66] = "💓",
            [76] = "👍",
            [77] = "👎",
            [78] = "🤝",
            [79] = "✌️",
            [175] = "😍",
            [176] = "😡",
            [182] = "😂",
            [282] = "🫡",
            [311] = "🤯"
        };

        private readonly string _bridgeRoot;
        private readonly bool _useRclone;
        private readonly IHubRepository _repository;
        private CancellationTokenSource? _cts;
        private Task? _pollTask;

        public TeamsHubAdapter(string bridgeRoot, bool useRclone, IHubRepository repository)
        {
            _bridgeRoot = bridgeRoot ?? throw new ArgumentNullException(nameof(bridgeRoot));
            _useRclone = useRclone;
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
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
            _pollTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = AdapterStatus.Disconnected;
            _cts?.Cancel();
            return Task.CompletedTask;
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
            var graphBody = BuildGraphBody(segments);

            var outboxItem = new JObject
            {
                ["chatId"] = nativeChatId,
                ["clientMsgId"] = msgId,
                ["graphBody"] = graphBody,
                ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };

            string fileName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}.json";
            string json = outboxItem.ToString(Formatting.Indented);
            await WriteBridgeFileAsync("outbox", fileName, json, ct).ConfigureAwait(false);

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
                Segments = new List<HubSegmentDto>(segments)
            };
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
            => Task.CompletedTask;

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

        public static string ExtractTeamsText(string? htmlContent, JArray? attachments = null)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(htmlContent))
            {
                string s = EmojiTagRegex.Replace(htmlContent, m =>
                {
                    string alt = m.Groups[1].Value;
                    string title = m.Groups[2].Value;
                    return !string.IsNullOrEmpty(alt) ? alt : (!string.IsNullOrEmpty(title) ? title : string.Empty);
                });
                s = ImgTagRegex.Replace(s, m =>
                {
                    string alt = m.Groups[1].Value;
                    return !string.IsNullOrEmpty(alt) ? alt : "[image]";
                });
                s = HtmlTagRegex.Replace(s, string.Empty);
                s = WebUtility.HtmlDecode(s).Trim();
                if (!string.IsNullOrEmpty(s)) sb.Append(s);
            }

            if (attachments != null)
            {
                foreach (var att in attachments)
                {
                    string? name = att["name"]?.Value<string>();
                    if (!string.IsNullOrEmpty(name))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append($"[attachment: {name}]");
                    }
                }
            }

            return sb.ToString().Trim();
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
                else if (seg.Type == "face" && int.TryParse(seg.Text, out int faceId))
                {
                    html.Append(WebUtility.HtmlEncode(MapQqFaceToEmoji(faceId)));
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

        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task WriteBridgeFileAsync(string subDir, string fileName, string content, CancellationToken ct)
        {
            if (!_useRclone)
            {
                string dir = Path.Combine(_bridgeRoot, subDir);
                Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, Encoding.UTF8, ct).ConfigureAwait(false);
                return;
            }

            string tempFile = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(tempFile, content, Encoding.UTF8, ct).ConfigureAwait(false);
                string remoteTarget = $"{_bridgeRoot.TrimEnd('/')}/{subDir}/{fileName}";
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "rclone",
                    ArgumentList = { "copyto", tempFile, remoteTarget },
                    RedirectStandardError = true,
                    UseShellExecute = false
                });
                if (proc != null)
                {
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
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
