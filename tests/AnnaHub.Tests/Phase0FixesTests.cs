using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Adapters.OneBot11;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class Phase0FixesTests
    {
        private static byte[] Png(params byte[] trailing)
        {
            byte[] magic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            return magic.Concat(trailing).ToArray();
        }

        [Fact]
        public async Task ClientUploadEndpoint_EnforcesFailClosedAuthSizeAndSavesMedia()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-client-upload-" + Guid.NewGuid().ToString("N"));
            try
            {
                await using (var unconfiguredApp = await StartMediaAppAsync(tempDir, clientToken: null, maxClientUploadBytes: 64))
                using (var http = new HttpClient { BaseAddress = new Uri(unconfiguredApp.Url) })
                {
                    using var content = new ByteArrayContent(Png(1, 2, 3));
                    content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    var resp = await http.PostAsync("/media/client-upload", content);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
                }

                await using (var app = await StartMediaAppAsync(tempDir, clientToken: "client-tok-123", maxClientUploadBytes: 64))
                using (var http = new HttpClient { BaseAddress = new Uri(app.Url) })
                {
                    using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/media/client-upload"))
                    {
                        badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
                        badReq.Content = new ByteArrayContent(Png(1, 2, 3));
                        badReq.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                        var badResp = await http.SendAsync(badReq);
                        Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
                    }

                    byte[] payload = Png(10, 20, 30, 40);
                    string uploadedId;
                    using (var okReq = new HttpRequestMessage(HttpMethod.Post, "/media/client-upload"))
                    {
                        okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "client-tok-123");
                        okReq.Headers.Add("X-File-Name", "shot.png");
                        okReq.Content = new ByteArrayContent(payload);
                        okReq.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                        var okResp = await http.SendAsync(okReq);
                        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

                        var json = JObject.Parse(await okResp.Content.ReadAsStringAsync());
                        uploadedId = json.Value<string>("media_id") ?? string.Empty;
                        string url = json.Value<string>("url") ?? string.Empty;
                        Assert.EndsWith(".png", uploadedId);
                        Assert.StartsWith($"/media/{uploadedId}?token=", url);
                    }

                    var store = app.App.Services.GetRequiredService<IHubMediaStore>();
                    var cached = await store.ReadCachedMediaAsync(uploadedId);
                    Assert.NotNull(cached);
                    Assert.Equal("image/png", cached!.MimeType);
                    Assert.Equal(payload, cached.Data);

                    using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/media/client-upload"))
                    {
                        bigReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "client-tok-123");
                        bigReq.Content = new ByteArrayContent(Png(Enumerable.Repeat((byte)5, 128).ToArray()));
                        bigReq.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                        var bigResp = await http.SendAsync(bigReq);
                        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
                    }
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task MediaStore_ExtractLocalMediaIdAndRejectTraversalOrProxy()
        {
            Assert.True(MediaProxyService.TryExtractLocalMediaId("/media/abc123.png?token=xyz", out string id1));
            Assert.Equal("abc123.png", id1);
            Assert.True(MediaProxyService.TryExtractLocalMediaId("media/abc123.png?token=xyz", out string id1b));
            Assert.Equal("abc123.png", id1b);

            // Absolute URL must NOT match unless allowedHubOrigin matches.
            Assert.False(MediaProxyService.TryExtractLocalMediaId("http://localhost:5100/media/def456.jpg?token=1", out _));
            Assert.True(MediaProxyService.TryExtractLocalMediaId(
                "http://localhost:5100/media/def456.jpg?token=1",
                out string id2,
                out string? tok2,
                new Uri("http://localhost:5100")));
            Assert.Equal("def456.jpg", id2);
            Assert.Equal("1", tok2);

            // Missing token, unauthenticated media:, proxy_*, proxy endpoint, and traversal must be rejected.
            Assert.False(MediaProxyService.TryExtractLocalMediaId("/media/abc123.png", out _));
            Assert.False(MediaProxyService.TryExtractLocalMediaId("media:ghi789.mp4", out _));
            Assert.False(MediaProxyService.TryExtractLocalMediaId("/media/proxy_deadbeef.jpg?token=xyz", out _));
            Assert.False(MediaProxyService.TryExtractLocalMediaId("/media/proxy/image?url=https://example.com/a.png", out _));
            Assert.False(MediaProxyService.TryExtractLocalMediaId("/media/../secret.key?token=xyz", out _));
            Assert.False(MediaProxyService.TryExtractLocalMediaId("media:../secret.key", out _));

            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-store-trav-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new MediaProxyService(tempDir, "test-secret", new MediaProxyOptions { MaxClientUploadBytes = 10 });
                Assert.Null(await service.ReadCachedMediaAsync("../secret.key"));
                Assert.Null(await service.ReadCachedMediaAsync(".media-signing-key"));

                // Proxy cache files must never be readable via ReadCachedMediaAsync.
                string proxyFile = Path.Combine(tempDir, "proxy_abc123.jpg");
                await File.WriteAllBytesAsync(proxyFile, Png(1, 2, 3));
                Assert.Null(await service.ReadCachedMediaAsync("proxy_abc123.jpg"));

                // Byte cap must be enforced before reading file contents.
                await using var ms = new MemoryStream(Png(1, 2, 3, 4, 5, 6, 7, 8));
                var (bigId, bigUrl) = await service.SaveUploadAsync(ms, "big.png", "image/png", maxBytesOverride: 64);
                var tooLargeEx = await Assert.ThrowsAsync<MediaValidationException>(() => service.ReadCachedMediaAsync(bigId, maxBytes: 10));
                Assert.True(tooLargeEx.TooLarge);

                // LocalOutgoingMediaResolver negative regression cases.
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = $"/media/{bigId}" }, service));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = $"/media/{bigId}?token=wrong" }, service));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", FileId = $"media:{bigId}" }, service));
                string proxyToken = service.CreateToken("proxy_abc123.jpg");
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = $"/media/proxy_abc123.jpg?token={proxyToken}" }, service));
                var oversizedOutEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = bigUrl }, service));
                Assert.IsType<MediaValidationException>(oversizedOutEx.InnerException);

                // Foreign absolute URL with /media/<id>?token=... must NOT be hijacked as local media.
                var foreignRes = await LocalOutgoingMediaResolver.ResolveAsync(
                    new HubSegmentDto { Type = "image", Url = $"https://other.example{bigUrl}" },
                    service);
                Assert.Equal(OutgoingMediaKind.RemoteUrl, foreignRes.Kind);
                Assert.Equal($"https://other.example{bigUrl}", foreignRes.RawValue);

                // Bare FileId without token must NOT read from local cache.
                var bareRes = await LocalOutgoingMediaResolver.ResolveAsync(
                    new HubSegmentDto { Type = "image", FileId = bigId },
                    service);
                Assert.Equal(OutgoingMediaKind.Other, bareRes.Kind);
                Assert.Null(bareRes.Media);

                // Malformed base64 must throw clear InvalidOperationException.
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = "base64://!!!not-valid!!!" }, service));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    LocalOutgoingMediaResolver.ResolveAsync(new HubSegmentDto { Type = "image", Url = "data:image/png;base64,!!!not-valid!!!" }, service));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task InternalAdapterWebSocket_FailsClosedWhenTokenMissingOrInvalid()
        {
            var repo = new StubRepo();
            var router = new HubRouterService(repo);
            var host = new SidecarAdapterHost(router);

            var missingConfig = new ConfigurationBuilder().Build();
            var ctxMissing = CreateFakeWebSocketContext();
            await HubWebSocketMiddleware.HandleAdapterWebSocketAsync(ctxMissing, host, missingConfig);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctxMissing.Response.StatusCode);

            var configured = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Hub:AdapterToken"] = "adapter-secret" })
                .Build();
            var ctxBad = CreateFakeWebSocketContext();
            ctxBad.Request.Headers["X-Adapter-Token"] = "wrong-token";
            await HubWebSocketMiddleware.HandleAdapterWebSocketAsync(ctxBad, host, configured);
            Assert.Equal(StatusCodes.Status401Unauthorized, ctxBad.Response.StatusCode);
        }

        [Fact]
        public async Task OneBot11Adapter_HandlesNullDataFailureAndResolvesLocalAndDataMediaToBase64()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-ob11-media-" + Guid.NewGuid().ToString("N"));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var receivedActions = new List<JObject>();
            var responseQueue = new Queue<JObject>();
            responseQueue.Enqueue(new JObject
            {
                ["status"] = "ok",
                ["retcode"] = 0,
                ["data"] = new JObject { ["user_id"] = 10001, ["nickname"] = "Bot" }
            });
            responseQueue.Enqueue(new JObject
            {
                ["status"] = "failed",
                ["retcode"] = 100,
                ["wording"] = "Image send failed",
                ["data"] = JValue.CreateNull()
            });
            responseQueue.Enqueue(new JObject
            {
                ["status"] = "ok",
                ["retcode"] = 0,
                ["data"] = JValue.CreateNull()
            });
            responseQueue.Enqueue(new JObject
            {
                ["status"] = "ok",
                ["retcode"] = 0,
                ["data"] = new JObject { ["message_id"] = 42 }
            });

            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task serverTask = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync(serverCts.Token);
                using var stream = tcp.GetStream();
                await PerformWebSocketHandshakeAsync(stream, serverCts.Token);
                using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));

                var buf = new byte[64 * 1024];
                while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buf, serverCts.Token);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    var req = JObject.Parse(Encoding.UTF8.GetString(ms.ToArray()));
                    string? action = req.Value<string>("action");
                    string? echo = req.Value<string>("echo");

                    JObject resp;
                    if (action is "get_login_info" or "send_private_msg" or "send_group_msg")
                    {
                        receivedActions.Add(req);
                        resp = responseQueue.Count > 0
                            ? responseQueue.Dequeue()
                            : new JObject { ["status"] = "ok", ["retcode"] = 0, ["data"] = new JObject() };
                    }
                    else
                    {
                        resp = new JObject { ["status"] = "ok", ["retcode"] = 0, ["data"] = new JArray() };
                    }

                    resp["echo"] = echo;
                    byte[] bytes = Encoding.UTF8.GetBytes(resp.ToString(Newtonsoft.Json.Formatting.None));
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, serverCts.Token);
                }
            });

            try
            {
                var mediaService = new MediaProxyService(tempDir, "test-secret");
                byte[] imgBytes = Png(7, 8, 9, 10);
                string expectedB64 = "base64://" + Convert.ToBase64String(imgBytes);
                await using var imgStream = new MemoryStream(imgBytes);
                var (mediaId, mediaUrl) = await mediaService.SaveUploadAsync(imgStream, "pic.png", "image/png");

                var adapter = new OneBot11HubAdapter($"ws://127.0.0.1:{port}/", null, new StubRepo(), "auto", mediaService);
                await adapter.StartAsync(serverCts.Token);

                var failEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    adapter.SendMessageAsync("qq:private:20002", new[] { new HubSegmentDto { Type = "text", Text = "hi" } }, ct: serverCts.Token));
                Assert.Contains("Image send failed", failEx.Message);
                Assert.Contains("100", failEx.Message);

                var nullDataEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    adapter.SendMessageAsync("qq:private:20002", new[] { new HubSegmentDto { Type = "text", Text = "hi" } }, ct: serverCts.Token));
                Assert.Contains("message_id", nullDataEx.Message);

                var sent = await adapter.SendMessageAsync(
                    "qq:private:20002",
                    new[]
                    {
                        new HubSegmentDto { Type = "image", Url = mediaUrl },
                        new HubSegmentDto { Type = "audio", Url = mediaUrl },
                        new HubSegmentDto { Type = "video", Url = "data:video/mp4;base64,QUJD" },
                        new HubSegmentDto { Type = "file", Url = "base64://WFla" }
                    },
                    ct: serverCts.Token);

                Assert.Equal("qq:42", sent.MessageId);
                var sendMsgCall = receivedActions.Last(a => a.Value<string>("action") == "send_private_msg");
                var msgSegs = (JArray)sendMsgCall["params"]!["message"]!;
                Assert.Equal(expectedB64, msgSegs[0]["data"]?["file"]?.ToString());
                Assert.Equal("record", msgSegs[1]["type"]?.ToString());
                Assert.Equal(expectedB64, msgSegs[1]["data"]?["file"]?.ToString());
                Assert.Equal("base64://QUJD", msgSegs[2]["data"]?["file"]?.ToString());
                Assert.Equal("base64://WFla", msgSegs[3]["data"]?["file"]?.ToString());

                await adapter.StopAsync(serverCts.Token);
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { }
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        private static async Task PerformWebSocketHandshakeAsync(NetworkStream stream, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var buf = new byte[4096];
            while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n <= 0) throw new EndOfStreamException();
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }

            string key = string.Empty;
            foreach (string line in sb.ToString().Split("\r\n"))
            {
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    key = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                    break;
                }
            }

            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                              "Upgrade: websocket\r\n" +
                              "Connection: Upgrade\r\n" +
                              $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
            await stream.FlushAsync(ct);
        }

        private static async Task<RunningTestApp> StartMediaAppAsync(string cacheDir, string? clientToken, long maxClientUploadBytes)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            if (!string.IsNullOrEmpty(clientToken))
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hub:ClientToken"] = clientToken
                });
            }

            builder.Services.AddSingleton<IHubRepository, StubRepo>();
            builder.Services.AddSingleton<HubRouterService>();
            var mediaService = new MediaProxyService(cacheDir, "test-secret", new MediaProxyOptions
            {
                MaxClientUploadBytes = maxClientUploadBytes,
                MaxUploadBytes = maxClientUploadBytes * 2
            });
            builder.Services.AddSingleton(mediaService);
            builder.Services.AddSingleton<IHubMediaStore>(mediaService);

            var app = builder.Build();
            app.MapMediaEndpoints();
            await app.StartAsync();
            string url = app.Urls.First();
            return new RunningTestApp(app, url);
        }

        private static DefaultHttpContext CreateFakeWebSocketContext()
        {
            var ctx = new DefaultHttpContext();
            ctx.Features.Set<IHttpWebSocketFeature>(new FakeWebSocketFeature());
            return ctx;
        }

        private sealed class RunningTestApp : IAsyncDisposable
        {
            public WebApplication App { get; }
            public string Url { get; }
            public RunningTestApp(WebApplication app, string url) { App = app; Url = url; }
            public async ValueTask DisposeAsync()
            {
                await App.StopAsync();
                await App.DisposeAsync();
            }
        }

        private sealed class FakeWebSocketFeature : IHttpWebSocketFeature
        {
            public bool IsWebSocketRequest => true;
            public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new InvalidOperationException("Should not accept");
        }

        [Fact]
        public void PgHubRepository_StripJsonNul_PreservesEscapedLiteralBackslashU0000AndNormalizesKeys()
        {
            Assert.Equal("qq:group:123", PgHubRepository.BuildChatKey("q\0q", "group:12\03"));
            Assert.Equal("qq:group:123:msg1", PgHubRepository.BuildMessageKey("q\0q", "group:123", "ms\0g1"));

            // Raw NUL byte stripped
            Assert.Equal("[\"ab\"]", PgHubRepository.StripJsonNul("[\"a\0b\"]"));
            // JSON \u0000 escape stripped
            Assert.Equal("[\"ab\"]", PgHubRepository.StripJsonNul("[\"a\\u0000b\"]"));
            // Literal text "\u0000" (serialized as \\u0000) MUST stay intact and valid JSON
            string escapedLiteral = "[\"a\\\\u0000b\"]";
            string strippedEscaped = PgHubRepository.StripJsonNul(escapedLiteral);
            Assert.Equal(escapedLiteral, strippedEscaped);
            Assert.Equal("a\\u0000b", JArray.Parse(strippedEscaped)[0]!.Value<string>());
            // Three backslashes + u0000 -> keep one literal backslash (two JSON backslashes), drop \u0000
            string triple = "[\"a\\\\\\u0000b\"]";
            string strippedTriple = PgHubRepository.StripJsonNul(triple);
            Assert.Equal("[\"a\\\\b\"]", strippedTriple);
            Assert.Equal("a\\b", JArray.Parse(strippedTriple)[0]!.Value<string>());
        }

        [Fact]
        public void MediaProxyService_RelativeMediaPathParsesWhileFileUriIsRejected()
        {
            Assert.True(MediaProxyService.TryExtractLocalMediaId("/media/abc123.jpg?token=sig1", out string id, out string? tok));
            Assert.Equal("abc123.jpg", id);
            Assert.Equal("sig1", tok);
            Assert.False(MediaProxyService.TryExtractLocalMediaId("file:///media/abc123.jpg?token=sig1", out _, out _));
            Assert.False(LocalOutgoingMediaResolver.IsLocalHubMediaCandidate("file:///media/proxy/image?url=https://x.test/a.jpg", allowedHubOrigin: null));
            Assert.True(LocalOutgoingMediaResolver.IsLocalHubMediaCandidate("/media/proxy/image?url=https://x.test/a.jpg", allowedHubOrigin: null));
        }

        [Fact]
        public async Task GetMediaEndpoint_AcceptsAdapterTokenWithValidHmacAndFailsClosedOtherwise()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-get-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                var proxy = new MediaProxyService(tempDir, signingSecret: "test-media-secret");
                using var ms = new MemoryStream(Png(1, 2, 3, 4));
                var (mediaId, signedUrl) = await proxy.SaveUploadAsync(ms, "ok.png", "image/png");

                await using var app = await StartMediaGetAppAsync(proxy, clientToken: null, adapterToken: "adp-secret");
                using var http = new HttpClient { BaseAddress = new Uri(app.Url) };

                // No token -> 401
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(signedUrl)).StatusCode);

                // Valid X-Adapter-Token + bad HMAC -> 401
                using (var badHmac = new HttpRequestMessage(HttpMethod.Get, $"/media/{mediaId}?token=deadbeef"))
                {
                    badHmac.Headers.Add("X-Adapter-Token", "adp-secret");
                    Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(badHmac)).StatusCode);
                }

                // Valid X-Adapter-Token + valid HMAC -> 200
                using (var okReq = new HttpRequestMessage(HttpMethod.Get, signedUrl))
                {
                    okReq.Headers.Add("X-Adapter-Token", "adp-secret");
                    var okResp = await http.SendAsync(okReq);
                    Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
                }

                // Neither token configured -> 503
                await using var closedApp = await StartMediaGetAppAsync(proxy, clientToken: null, adapterToken: null);
                using var closedHttp = new HttpClient { BaseAddress = new Uri(closedApp.Url) };
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await closedHttp.GetAsync(signedUrl)).StatusCode);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private static async Task<RunningTestApp> StartMediaGetAppAsync(MediaProxyService proxy, string? clientToken, string? adapterToken)
        {
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var dict = new Dictionary<string, string?>();
            if (clientToken != null) dict["Hub:ClientToken"] = clientToken;
            if (adapterToken != null) dict["Hub:AdapterToken"] = adapterToken;
            builder.Configuration.AddInMemoryCollection(dict);
            builder.Services.AddSingleton(proxy);
            builder.Services.AddSingleton<IHubMediaStore>(proxy);
            builder.Services.AddSingleton<IHubRepository>(new StubRepo());
            builder.Services.AddSingleton<HubRouterService>();
            var app = builder.Build();
            app.MapMediaEndpoints();
            await app.StartAsync();
            return new RunningTestApp(app, app.Urls.First());
        }

        private sealed class StubRepo : IHubRepository
        {
            public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default) => Task.CompletedTask;
            public Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubChatDto> { Items = new List<HubChatDto>() });
            public Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult(true);
            public Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult<int?>(1);
            public Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default)
                => Task.FromResult(new UpsertMessageOutcome(true, false, message));
            public Task<bool> ReplaceMessageIdAsync(string platform, string chatId, string oldMessageId, string newMessageId, long? newTimestamp = null, CancellationToken ct = default) => Task.FromResult(true);
            public Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string platform, string chatId, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() });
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
