using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Adapters.Teams;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class TeamsAndMediaTests
    {
        [Fact]
        public void ExtractTeamsText_OmitsResolvedAttachmentPlaceholders()
        {
            var attachments = new JArray
            {
                new JObject { ["id"] = "att-1", ["contentType"] = "reference", ["name"] = "Anna_TD_SSR4+.png" },
                new JObject { ["id"] = "att-2", ["contentType"] = "reference", ["name"] = "spec.pdf" }
            };
            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "att-1" };

            string text = TeamsHubAdapter.ExtractTeamsText("<p>hello</p><attachment id=\"att-1\"></attachment>", attachments, resolved);

            Assert.Equal("hello [attachment: spec.pdf]", text);
        }

        [Fact]
        public async Task ExtractAttachmentMediaAsync_DecodesNestedPowerAutomateContentAndFiles()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-att-" + Guid.NewGuid().ToString("N"));
            try
            {
                var media = new MediaProxyService(tempDir, "test-secret");
                var adapter = new TeamsHubAdapter(tempDir, useRclone: false, new NoOpTeamsRepo(), mediaStore: media);
                string pngB64 = Convert.ToBase64String(new byte[]
                {
                    0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04
                });
                string pdfB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("%PDF-1.4\n"));

                var attachments = new JArray
                {
                    new JObject { ["id"] = "att-img", ["contentType"] = "reference", ["name"] = "Anna_TD_SSR4+.png" },
                    new JObject { ["id"] = "att-pdf", ["contentType"] = "reference", ["name"] = "notes.pdf" }
                };
                var attachmentContents = new JArray
                {
                    new JObject
                    {
                        ["id"] = "att-img",
                        ["name"] = "Anna_TD_SSR4+.png",
                        ["content"] = new JObject
                        {
                            ["$content-type"] = "image/png",
                            ["$content"] = pngB64
                        }
                    },
                    new JObject
                    {
                        ["id"] = "att-pdf",
                        ["name"] = "notes.pdf",
                        ["contentBytes"] = pdfB64
                    }
                };

                var (segments, resolvedKeys) = await adapter.ExtractAttachmentMediaAsync(attachments, attachmentContents, "m1", CancellationToken.None);

                Assert.Equal(2, segments.Count);
                Assert.Equal("image", segments[0].Type);
                Assert.Equal("image/png", segments[0].MimeType);
                Assert.Contains("/media/", segments[0].Url);

                Assert.Equal("file", segments[1].Type);
                Assert.Equal("notes.pdf", segments[1].FileName);
                Assert.Equal("application/pdf", segments[1].MimeType);
                Assert.Contains("att-img", resolvedKeys);
                Assert.Contains("Anna_TD_SSR4+.png", resolvedKeys);
                Assert.Contains("att-pdf", resolvedKeys);
                Assert.Contains("notes.pdf", resolvedKeys);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void DetectSelfAadFromChatIds_FindsCommonGuidAcrossOneOnOneChats()
        {
            string selfGuid = "11111111-2222-3333-4444-555555555555";
            var chatIds = new[]
            {
                $"19:{selfGuid}_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee@unq.gbl.spaces",
                $"19:ffffffff-0000-1111-2222-333333333333_{selfGuid}@unq.gbl.spaces",
                "19:some-group-chat@thread.v2"
            };

            string? detected = TeamsHubAdapter.DetectSelfAadFromChatIds(chatIds);
            Assert.Equal(selfGuid, detected);
        }

        [Fact]
        public void DecodeBomJson_StripsUtf8BomAndParses()
        {
            string withBom = "\ufeff{\"status\":\"ok\",\"count\":3}";
            JToken parsed = TeamsHubAdapter.DecodeBomJson(withBom);
            Assert.Equal("ok", parsed.Value<string>("status"));
            Assert.Equal(3, parsed.Value<int>("count"));
        }

        [Fact]
        public void BuildGraphBody_MapsQqFaceToEmojiAndIncludesHostedContents()
        {
            var segments = new List<HubSegmentDto>
            {
                new() { Type = "text", Text = "Hi " },
                new() { Type = "face", Text = "76" },
                new() { Type = "image", Url = "AQIDBA==", MimeType = "image/png" }
            };

            JObject graphBody = TeamsHubAdapter.BuildGraphBody(segments);
            string html = graphBody["body"]?["content"]?.Value<string>() ?? string.Empty;

            Assert.Contains("Hi 👍", System.Net.WebUtility.HtmlDecode(html));
            Assert.Contains("../hostedContents/1/$value", html);

            var hosted = graphBody["hostedContents"] as JArray;
            Assert.NotNull(hosted);
            Assert.Single(hosted!);
            Assert.Equal("AQIDBA==", hosted![0]["contentBytes"]?.Value<string>());
        }

        [Fact]
        public void NormalizeOutgoingSegmentsForEcho_ConvertsFaceToEmojiText()
        {
            var normalized = TeamsHubAdapter.NormalizeOutgoingSegmentsForEcho(new List<HubSegmentDto>
            {
                new() { Type = "text", Text = "ok " },
                new() { Type = "face", TargetId = "76" }
            });

            Assert.Equal(2, normalized.Count);
            Assert.Equal("text", normalized[1].Type);
            Assert.Equal("👍", normalized[1].Text);
        }

        [Fact]
        public async Task MediaProxyService_UploadAndTokenValidationRoundtrip()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new MediaProxyService(tempDir, "test-secret");
                await using var ms = new MemoryStream(new byte[]
                {
                    0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                    (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o'
                });
                var (mediaId, url) = await service.SaveUploadAsync(ms, "sample.png", "image/png");

                Assert.EndsWith(".png", mediaId);
                Assert.Contains(mediaId, url);

                string token = service.CreateToken(mediaId);
                Assert.True(service.ValidateToken(mediaId, token));
                Assert.False(service.ValidateToken(mediaId, "invalid-token"));

                var fetched = await service.GetMediaAsync(mediaId);
                Assert.NotNull(fetched);
                Assert.Equal("image/png", fetched!.MimeType);
                Assert.True(File.Exists(fetched.FilePath));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        private sealed class CapturingHttpHandler : HttpMessageHandler
        {
            private readonly HttpStatusCode _statusCode;
            private readonly string _responseBody;
            public int CallCount { get; private set; }
            public Uri? LastUri { get; private set; }
            public string? LastBody { get; private set; }
            public string? LastContentType { get; private set; }

            public CapturingHttpHandler(HttpStatusCode statusCode = HttpStatusCode.Accepted, string responseBody = "")
            {
                _statusCode = statusCode;
                _responseBody = responseBody;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                CallCount++;
                LastUri = request.RequestUri;
                LastContentType = request.Content?.Headers.ContentType?.MediaType;
                LastBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                return new HttpResponseMessage(_statusCode)
                {
                    Content = new StringContent(_responseBody, Encoding.UTF8, "text/plain")
                };
            }
        }

        private sealed class NoOpTeamsRepo : IHubRepository
        {
            public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default) => Task.CompletedTask;
            public Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubChatDto> { Items = new List<HubChatDto>(), HasMore = false });
            public Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult(true);
            public Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult<int?>(1);
            public Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default)
                => Task.FromResult(new UpsertMessageOutcome(true, false, message));
            public Task<bool> ReplaceMessageIdAsync(string platform, string chatId, string oldMessageId, string newMessageId, long? newTimestamp = null, CancellationToken ct = default)
                => Task.FromResult(true);
            public Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string platform, string chatId, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>(), HasMore = false });
            public Task<HubPageResult<HubMessageDto>> SearchMessagesAsync(string? platform, string? chatId, string query, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>(), HasMore = false });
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

        [Fact]
        public async Task ResolveFileUrlAsync_CallsFetchWebhookAndCachesResolvedMedia()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-fetchfile-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(tempDir, "files"));
                var media = new MediaProxyService(tempDir, "test-secret");
                const string fetchUrl = "https://example.powerplatform.com/workflows/fetch/triggers/manual/paths/invoke?sig=secret";
                byte[] pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4\nfetched on demand\n");

                using var handler = new FileWritingHttpHandler(tempDir, pdfBytes);
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: media,
                    httpClient: httpClient,
                    fetchFileWebhookUrl: fetchUrl);

                // Seed a pending reference attachment through the private helper? Use ExtractPendingReferenceFileSegments via reflection-free approach:
                // Actually write an inbox json file and run PollInboxAsync? Even simpler: call internal/public via reflection!
                var method = typeof(TeamsHubAdapter).GetMethod("ExtractPendingReferenceFileSegments", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(method);
                var atts = new JArray
                {
                    new JObject
                    {
                        ["id"] = "att-pdf-1",
                        ["contentType"] = "reference",
                        ["name"] = "spec.pdf",
                        ["contentUrl"] = "https://tenant-my.sharepoint.com/personal/alice/Documents/spec.pdf"
                    }
                };
                var tuple = ((List<HubSegmentDto> Files, HashSet<string> HandledKeys))method!.Invoke(
                    adapter,
                    new object[] { atts, new HashSet<string>(StringComparer.OrdinalIgnoreCase), "teams:19:chat@thread.v2", "m-42" })!;

                Assert.Single(tuple.Files);
                string fileId = tuple.Files[0].FileId!;
                Assert.Equal(string.Empty, tuple.Files[0].Url);

                string? url1 = await adapter.ResolveFileUrlAsync("teams:19:chat@thread.v2", fileId, CancellationToken.None);
                string? url2 = await adapter.ResolveFileUrlAsync("teams:19:chat@thread.v2", fileId, CancellationToken.None);

                Assert.NotNull(url1);
                Assert.Contains("/media/", url1!);
                Assert.Contains("name=spec.pdf", url1!);
                Assert.Equal(url1, url2);
                Assert.Equal(1, handler.CallCount);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        private sealed class FileWritingHttpHandler : HttpMessageHandler
        {
            private readonly string _bridgeRoot;
            private readonly byte[] _fileBytes;
            public int CallCount { get; private set; }

            public FileWritingHttpHandler(string bridgeRoot, byte[] fileBytes)
            {
                _bridgeRoot = bridgeRoot;
                _fileBytes = fileBytes;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                CallCount++;
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "{}";
                var obj = JObject.Parse(body);
                string reqId = obj["requestId"]?.Value<string>() ?? "unknown";
                string outPath = Path.Combine(_bridgeRoot, "files", $"{reqId}.bin");
                await File.WriteAllBytesAsync(outPath, _fileBytes, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
        }

        [Fact]
        public async Task SendMessageAsync_NonImageFileSegment_PostsFileBase64ToWebhook()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-fileout-" + Guid.NewGuid().ToString("N"));
            try
            {
                byte[] pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4\nhello teams\n");
                var media = new MediaProxyService(tempDir, "test-secret");
                string url;
                await using (var ms = new MemoryStream(pdfBytes))
                {
                    (_, url) = await media.SaveUploadAsync(ms, "report.pdf", "application/pdf");
                }

                const string webhookUrl = "https://example.powerplatform.com/workflows/abc/triggers/manual/paths/invoke?sig=secret";
                using var handler = new CapturingHttpHandler(HttpStatusCode.Accepted);
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: media,
                    useWebhookSend: true,
                    sendWebhookUrl: webhookUrl,
                    httpClient: httpClient);

                await adapter.SendMessageAsync(
                    "teams:19:chat-pdf@unq.gbl.spaces",
                    new List<HubSegmentDto> { new() { Type = "file", Url = url, FileName = "../bad#report.pdf", MimeType = "application/pdf" } },
                    clientMsgId: "cli-pdf");

                Assert.Equal(1, handler.CallCount);
                var payload = JObject.Parse(handler.LastBody!);
                Assert.EndsWith("_bad_report.pdf", payload["fileName"]?.Value<string>());
                Assert.Equal("application/pdf", payload["mimeType"]?.Value<string>());
                Assert.Equal(Convert.ToBase64String(pdfBytes), payload["fileBase64"]?.Value<string>());
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task SendMessageAsync_ImageFileSegment_SendsAsHostedContentInlineImage()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-imgfile-" + Guid.NewGuid().ToString("N"));
            try
            {
                byte[] pngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04 };
                var media = new MediaProxyService(tempDir, "test-secret");
                string url;
                await using (var ms = new MemoryStream(pngBytes))
                {
                    (_, url) = await media.SaveUploadAsync(ms, "Screenshot.png", "image/png");
                }

                const string webhookUrl = "https://example.powerplatform.com/workflows/abc/triggers/manual/paths/invoke?sig=secret";
                using var handler = new CapturingHttpHandler(HttpStatusCode.Accepted);
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: media,
                    useWebhookSend: true,
                    sendWebhookUrl: webhookUrl,
                    httpClient: httpClient);

                await adapter.SendMessageAsync(
                    "teams:19:chat-img@unq.gbl.spaces",
                    new List<HubSegmentDto> { new() { Type = "file", Url = url, FileName = "Screenshot.png" } },
                    clientMsgId: "cli-imgfile");

                Assert.Equal(1, handler.CallCount);
                var payload = JObject.Parse(handler.LastBody!);
                var hosted = payload["graphBody"]?["hostedContents"] as JArray;
                Assert.NotNull(hosted);
                Assert.Single(hosted!);
                Assert.Equal(Convert.ToBase64String(pngBytes), hosted![0]["contentBytes"]?.Value<string>());
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task SendMessageAsync_WhenUseWebhookSendEnabled_PostsToWebhookAndSkipsOutbox()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-wh-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string webhookUrl = "https://example.powerplatform.com/workflows/abc/triggers/manual/paths/invoke?sig=secret";
                using var handler = new CapturingHttpHandler(HttpStatusCode.Accepted);
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: null,
                    useWebhookSend: true,
                    sendWebhookUrl: webhookUrl,
                    httpClient: httpClient);

                var echo = await adapter.SendMessageAsync(
                    "teams:19:chat-abc@unq.gbl.spaces",
                    new List<HubSegmentDto> { new() { Type = "text", Text = "Hello webhook" } },
                    clientMsgId: "cli-1");

                Assert.Equal(1, handler.CallCount);
                Assert.Equal(webhookUrl, handler.LastUri?.ToString());
                Assert.Equal("application/json", handler.LastContentType);
                Assert.NotNull(handler.LastBody);
                var payload = JObject.Parse(handler.LastBody!);
                Assert.Equal("19:chat-abc@unq.gbl.spaces", payload.Value<string>("chatId"));
                Assert.Equal("cli-1", payload.Value<string>("clientMsgId"));
                Assert.Equal("Hello webhook", payload.Value<string>("text"));
                Assert.NotNull(payload["graphBody"]);
                Assert.True(echo.IsOutgoing);
                Assert.False(Directory.Exists(Path.Combine(tempDir, "outbox")));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SendMessageAsync_WhenUseWebhookSendDisabled_WritesOutboxAndSkipsWebhook()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-ob-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var handler = new CapturingHttpHandler(HttpStatusCode.Accepted);
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: null,
                    useWebhookSend: false,
                    sendWebhookUrl: "https://example.powerplatform.com/invoke?sig=secret",
                    httpClient: httpClient);

                await adapter.SendMessageAsync(
                    "teams:19:chat-xyz@thread.v2",
                    new List<HubSegmentDto> { new() { Type = "text", Text = "Hello outbox" } },
                    clientMsgId: "cli-2");

                Assert.Equal(0, handler.CallCount);
                string outboxDir = Path.Combine(tempDir, "outbox");
                Assert.True(Directory.Exists(outboxDir));
                var files = Directory.GetFiles(outboxDir, "*.json");
                Assert.Single(files);
                var payload = JObject.Parse(await File.ReadAllTextAsync(files[0], Encoding.UTF8));
                Assert.Equal("19:chat-xyz@thread.v2", payload.Value<string>("chatId"));
                Assert.Equal("Hello outbox", payload.Value<string>("text"));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task SendMessageAsync_WhenWebhookReturnsError_ThrowsWithoutLeakingSignature()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-teams-err-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string secretSig = "SUPER_SECRET_SIG_TOKEN";
                using var handler = new CapturingHttpHandler(HttpStatusCode.BadGateway, "upstream failed");
                using var httpClient = new HttpClient(handler);
                var adapter = new TeamsHubAdapter(
                    tempDir,
                    useRclone: false,
                    new NoOpTeamsRepo(),
                    mediaStore: null,
                    useWebhookSend: true,
                    sendWebhookUrl: $"https://example.powerplatform.com/invoke?sig={secretSig}",
                    httpClient: httpClient);

                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    adapter.SendMessageAsync(
                        "teams:19:chat-err@unq.gbl.spaces",
                        new List<HubSegmentDto> { new() { Type = "text", Text = "fail" } }));

                Assert.Contains("502", ex.Message);
                Assert.DoesNotContain(secretSig, ex.Message);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
