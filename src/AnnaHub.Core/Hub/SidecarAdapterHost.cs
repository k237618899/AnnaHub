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
                            await _router.HandleAdapterEventAsync(new HubAdapterEvent
                            {
                                Platform = evt.Platform ?? proxy?.Platform ?? string.Empty,
                                Event = evt.Event ?? string.Empty,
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

        private sealed class SidecarProxyAdapter : IPlatformAdapter
        {
            private readonly WebSocket _socket;
            private readonly ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> _pendingCalls;
            private readonly SemaphoreSlim _sendLock = new(1, 1);

            public SidecarProxyAdapter(
                AdapterRegisterPayload reg,
                WebSocket socket,
                ConcurrentDictionary<string, TaskCompletionSource<HubResponse>> pendingCalls)
            {
                Platform = reg.Platform;
                DisplayName = reg.DisplayName ?? reg.Platform;
                SelfId = reg.SelfId;
                SelfDisplayName = reg.SelfName;
                Capabilities = reg.Capabilities ?? new HubCapabilities();
                _socket = socket;
                _pendingCalls = pendingCalls;
            }

            public string Platform { get; }
            public string DisplayName { get; }
            public string? SelfId { get; }
            public string? SelfDisplayName { get; }
            public HubCapabilities Capabilities { get; }
            public AdapterStatus Status => _socket.State == WebSocketState.Open ? AdapterStatus.Connected : AdapterStatus.Disconnected;
            public string? QrCodeData => null;

            public event EventHandler<HubAdapterEvent>? EventReceived;

            public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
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

            public async Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(string chatId, string? cursor, int limit, CancellationToken ct = default)
            {
                var resp = await CallAsync("messages.history", new JObject
                {
                    ["chat_id"] = chatId,
                    ["cursor"] = cursor,
                    ["limit"] = limit
                }, ct).ConfigureAwait(false);

                return resp.Data?.ToObject<HubPageResult<HubMessageDto>>() ?? new HubPageResult<HubMessageDto>
                {
                    Items = new List<HubMessageDto>(),
                    HasMore = false
                };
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
