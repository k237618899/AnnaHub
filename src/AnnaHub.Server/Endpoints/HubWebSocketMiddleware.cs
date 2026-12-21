using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;

namespace AnnaHub.Server.Endpoints
{
    public static class HubWebSocketMiddleware
    {
        public static async Task HandleClientWebSocketAsync(
            HttpContext context,
            HubRouterService router,
            IConfiguration config)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            string? expectedToken = config["Hub:ClientToken"] ?? Environment.GetEnvironmentVariable("ANNAHUB_CLIENT_TOKEN");
            if (!string.IsNullOrEmpty(expectedToken))
            {
                string? provided = ExtractBearerOrQueryToken(context);
                if (!string.Equals(provided, expectedToken, StringComparison.Ordinal))
                {
                    string auth = context.Request.Headers["Authorization"].ToString();
                    bool hasQuery = context.Request.Query.ContainsKey("access_token");
                    Console.Error.WriteLine(
                        $"[ws-auth] rejected len={provided?.Length ?? 0} auth={auth.Length} bearerPrefix={auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)} query={hasQuery} match={string.Equals(provided, expectedToken, StringComparison.Ordinal)}");
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var sendLock = new SemaphoreSlim(1, 1);

            string clientId = router.RegisterClient(async (evt, ct) =>
            {
                if (socket.State != WebSocketState.Open) return;
                byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(evt));
                await sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    sendLock.Release();
                }
            });

            var buffer = new byte[64 * 1024];
            try
            {
                while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
                {
                    string? raw = await ReceiveTextAsync(socket, buffer, context.RequestAborted).ConfigureAwait(false);
                    if (raw == null) break;

                    var req = JsonConvert.DeserializeObject<HubRequest>(raw);
                    if (req == null) continue;

                    var resp = await router.HandleClientRpcAsync(req, context.RequestAborted).ConfigureAwait(false);
                    byte[] respBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(resp));

                    await sendLock.WaitAsync(context.RequestAborted).ConfigureAwait(false);
                    try
                    {
                        if (socket.State == WebSocketState.Open)
                        {
                            await socket.SendAsync(new ArraySegment<byte>(respBytes), WebSocketMessageType.Text, true, context.RequestAborted).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        sendLock.Release();
                    }
                }
            }
            catch (WebSocketException)
            {
                // Client disconnected abruptly without a close handshake.
            }
            catch (OperationCanceledException)
            {
                // Connection cancelled / aborted.
            }
            finally
            {
                router.UnregisterClient(clientId);
            }
        }

        public static async Task HandleAdapterWebSocketAsync(
            HttpContext context,
            SidecarAdapterHost host,
            IConfiguration config)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            string? expectedToken = config["Hub:AdapterToken"] ?? Environment.GetEnvironmentVariable("ANNAHUB_ADAPTER_TOKEN");
            if (!string.IsNullOrEmpty(expectedToken))
            {
                string? provided = context.Request.Headers["X-Adapter-Token"].ToString();
                if (!string.Equals(provided, expectedToken, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await host.HandleConnectionAsync(socket, context.RequestAborted).ConfigureAwait(false);
        }

        private static string? ExtractBearerOrQueryToken(HttpContext context)
        {
            // Prefer an explicit query credential. Some WinRT MessageWebSocket builds add their
            // own Authorization value; that must not mask the access_token passed in the URI.
            if (context.Request.Query.TryGetValue("access_token", out var q) && !string.IsNullOrWhiteSpace(q))
            {
                return q.ToString();
            }

            string auth = context.Request.Headers["Authorization"].ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return auth.Substring("Bearer ".Length).Trim();
            }

            return null;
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
    }
}
