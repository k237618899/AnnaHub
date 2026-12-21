using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Hub
{
    public interface IAnchoredHistoryAdapter
    {
        Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(
            string chatId,
            string? cursor,
            int limit,
            HubMessageDto? anchor,
            CancellationToken ct = default);
    }

    public sealed class SidecarAdapterHost
    {
        private readonly HubRouterService _router;

        public SidecarAdapterHost(HubRouterService router)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
        }

        public async Task HandleConnectionAsync(WebSocket socket, CancellationToken ct)
        {
            SidecarProxyAdapter? proxy = null;
            var pendingCalls = new ConcurrentDictionary<string, TaskCompletionSource<HubResponse>>(StringComparer.Ordinal);
            var buffer = new byte[64 * 1024];

            try
            {
                while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    string? raw = await ReceiveTextAsync(socket, buffer, ct).ConfigureAwait(false);
                    if (raw == null) break;

                    var obj = JObject.Parse(raw);
                    string? type = obj.Value<string>("type");

                    if (type == "register")
                    {
                        var reg = obj["payload"]?.ToObject<AdapterRegisterPayload>() ?? obj.ToObject<AdapterRegisterPayload>();
                        if (reg != null && !string.IsNullOrWhiteSpace(reg.Platform))
                        {
                            proxy = new SidecarProxyAdapter(reg, socket, pendingCalls);
                            _router.RegisterAdapter(proxy);
                        }
                    }
                    else if (type == "event")
                    {
                        var evt = obj["payload"]?.ToObject<AdapterEventPayload>() ?? obj.ToObject<AdapterEventPayload>();
                        if (evt != null)
                        {
                            string eventName = evt.Event ?? string.Empty;
                            if (proxy != null && string.Equals(eventName, "platform.status", StringComparison.OrdinalIgnoreCase) && evt.Data != null)
                            {
                                proxy.UpdateStatus(
                                    evt.Data.Value<string>("status"),
                                    evt.Data.Value<string>("qr_code") ?? evt.Data.Value<string>("qr_data"),
                                    evt.Data.Value<string>("self_id"),
                                    evt.Data.Value<string>("self_name"));
                            }

                            await _router.HandleAdapterEventAsync(new HubAdapterEvent
                            {
                                Platform = evt.Platform ?? proxy?.Platform ?? string.Empty,
                                Event = eventName,
                                Timestamp = evt.Timestamp,
                                Data = evt.Data
                            }, ct).ConfigureAwait(false);
                        }
                    }
                    else if (type == "response" || (obj["id"] != null && obj["ok"] != null))
                    {
                        var resp = obj["payload"]?.ToObject<HubResponse>() ?? obj.ToObject<HubResponse>();
                        if (resp != null && !string.IsNullOrEmpty(resp.Id) && pendingCalls.TryRemove(resp.Id, out var tcs))
                        {
                            tcs.TrySetResult(resp);
                        }
                    }
                }
            }
            finally
            {
                if (proxy != null)
                {
                    _router.UnregisterAdapter(proxy.Platform);
                }

                foreach (var kvp in pendingCalls)
                {
                    kvp.Value.TrySetCanceled(ct);
                }
            }
        }

        private static async Task<string?> ReceiveTextAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        private sealed class SidecarProxyAdapter : IPlatformAdapter, IAnchoredHistoryAdapter
        {
            private readonly WebSocket _socket;
            private readonly ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> _pendingCalls;
            private readonly SemaphoreSlim _sendLock = new(1, 1);
            private AdapterStatus _status = AdapterStatus.Connected;
            private string? _qrCodeData;
            private string? _selfId;
            private string? _selfDisplayName;

            public SidecarProxyAdapter(
                AdapterRegisterPayload reg,
                WebSocket socket,
                ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> pendingCalls)
            {
                Platform = reg.Platform;
                DisplayName = reg.DisplayName ?? reg.Platform;
                _selfId = reg.SelfId;
                _selfDisplayName = reg.SelfName;
                Capabilities = reg.Capabilities ?? new HubCapabilities();
                _socket = socket;
                _pendingCalls = pendingCalls;
            }

            public string Platform { get; }
            public string DisplayName { get; }
            public string? SelfId => _selfId;
            public string? SelfDisplayName => _selfDisplayName;
            public HubCapabilities Capabilities { get; }
            public AdapterStatus Status => _socket.State == WebSocketState.Open ? _status : AdapterStatus.Disconnected;
            public string? QrCodeData => _qrCodeData;

            public void UpdateStatus(string? statusText, string? qrCodeData, string? selfId, string? selfName)
            {
                if (!string.IsNullOrWhiteSpace(statusText) && Enum.TryParse<AdapterStatus>(statusText.Replace("_", string.Empty), ignoreCase: true, out var parsed))
                {
                    _status = parsed;
                    if (parsed == AdapterStatus.Connected || parsed == AdapterStatus.Disconnected || parsed == AdapterStatus.Error)
                    {
                        _qrCodeData = null;
                    }
                }
                if (qrCodeData != null)
                {
                    _qrCodeData = string.IsNullOrWhiteSpace(qrCodeData) ? null : qrCodeData;
                }
                if (!string.IsNullOrWhiteSpace(selfId)) _selfId = selfId;
                if (!string.IsNullOrWhiteSpace(selfName)) _selfDisplayName = selfName;
            }

            public event EventHandler<HubAdapterEvent>? EventReceived;

            public async Task StartAsync(CancellationToken ct = default)
            {
                if (_socket.State != WebSocketState.Open) return;
                try
                {
                    using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    callCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await CallAsync("reconnect", new JObject(), callCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore if sidecar disconnected or does not implement reconnect
                }
            }

            public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

            public async Task<HubMessageDto> SendMessageAsync(
                string chatId,
                IReadOnlyList<HubSegmentDto> segments,
                string? replyToMessageId = null,
                string? clientMsgId = null,
                CancellationToken ct = default)
            {
                var resp = await CallAsync("messages.send", new JObject
                {
                    ["chat_id"] = chatId,
                    ["segments"] = JArray.FromObject(segments),
                    ["reply_to_message_id"] = replyToMessageId,
                    ["client_msg_id"] = clientMsgId
                }, ct).ConfigureAwait(false);

                return resp.Data?.ToObject<HubMessageDto>() ?? new HubMessageDto
                {
                    Platform = Platform,
                    ChatId = chatId,
                    MessageId = clientMsgId ?? Guid.NewGuid().ToString("N"),
                    IsOutgoing = true,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Segments = new List<HubSegmentDto>(segments)
                };
            }

            public Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(string chatId, string? cursor, int limit, CancellationToken ct = default)
                => FetchHistoryAsync(chatId, cursor, limit, null, ct);

            public async Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(
                string chatId,
                string? cursor,
                int limit,
                HubMessageDto? anchor,
                CancellationToken ct = default)
            {
                var args = new JObject
                {
                    ["chat_id"] = chatId,
                    ["cursor"] = cursor,
                    ["limit"] = limit
                };
                if (anchor != null && !string.IsNullOrWhiteSpace(anchor.MessageId))
                {
                    args["anchor_message_id"] = anchor.MessageId;
                    args["anchor_timestamp_ms"] = anchor.Timestamp;
                    args["anchor_is_from_me"] = anchor.IsOutgoing;
                }

                var resp = await CallAsync("messages.history", args, ct).ConfigureAwait(false);
                var page = resp.Data?.ToObject<HubPageResult<HubMessageDto>>();
                if (resp.Ok && page != null)
                {
                    return page;
                }

                // Keep a partial page if the adapter sent one, but never report a failed
                // history call as a complete empty page. Older sidecars that only return
                // ok=false are retryable by default.
                page ??= new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() };
                page.Items ??= new List<HubMessageDto>();
                page.Complete ??= false;
                page.Retryable ??= true;
                if (string.IsNullOrWhiteSpace(page.Error))
                {
                    page.Error = string.IsNullOrWhiteSpace(resp.Error)
                        ? "Remote history is temporarily unavailable."
                        : resp.Error;
                }
                return page;
            }

            public async Task<string?> ResolveMediaUrlAsync(string resourceId, CancellationToken ct = default)
            {
                if (string.IsNullOrWhiteSpace(resourceId)) return null;
                try
                {
                    var resp = await CallAsync("media.resolve", new JObject
                    {
                        ["resource_id"] = resourceId
                    }, ct).ConfigureAwait(false);
                    if (!resp.Ok) return null;
                    string? url = resp.Data?["url"]?.ToString();
                    return string.IsNullOrWhiteSpace(url) ? null : url;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return null;
                }
            }

            public Task<AdapterMediaResult?> FetchMediaAsync(string mediaIdOrUrl, CancellationToken ct = default)
                => Task.FromResult<AdapterMediaResult?>(null);

            public async Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default)
            {
                var resp = await CallAsync("chats.mark_read", new JObject { ["chat_id"] = chatId }, ct).ConfigureAwait(false);
                return resp.Ok;
            }

            public async Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default)
            {
                var resp = await CallAsync("messages.recall", new JObject
                {
                    ["chat_id"] = chatId,
                    ["message_id"] = messageId
                }, ct).ConfigureAwait(false);
                return resp.Ok;
            }

            public async Task SyncDirectoryAsync(CancellationToken ct = default)
            {
                await CallAsync("directory.sync", new JObject(), ct).ConfigureAwait(false);
            }

            private async Task<HubResponse> CallAsync(string action, JObject args, CancellationToken ct)
            {
                string id = Guid.NewGuid().ToString("N");
                var tcs = new TaskCompletionSource<HubResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCalls[id] = tcs;

                var call = new AdapterCallRequest
                {
                    Id = id,
                    Action = action,
                    Params = args
                };

                byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(call));
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                }
                finally
                {
                    _sendLock.Release();
                }

                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task.ConfigureAwait(false);
            }
        }
    }
}
