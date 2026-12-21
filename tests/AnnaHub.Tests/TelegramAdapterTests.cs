using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Adapters.Telegram;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Endpoints;
using AnnaHub.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class TelegramAdapterTests
    {
        private sealed class NoOpRepo : IHubRepository
        {
            public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default) => Task.CompletedTask;
            public Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubChatDto> { Items = new List<HubChatDto>(), HasMore = false });
            public Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult(true);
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
        public void CreateBuiltInAdapter_Telegram_ParsesConfigWithoutNetwork()
        {
            var repo = new NoOpRepo();
            string json = """
                {
                  "apiId": 123456,
                  "apiHash": "0123456789abcdef0123456789abcdef",
                  "sessionPath": "/tmp/test-tg.session",
                  "authMode": "qr"
                }
                """;

            var adapter = AdminEndpoints.CreateBuiltInAdapter("telegram", json, repo);
            Assert.NotNull(adapter);
            var tg = Assert.IsType<TelegramHubAdapter>(adapter);
            Assert.Equal(HubPlatforms.Telegram, tg.Platform);
            Assert.Equal("Telegram", tg.DisplayName);
            Assert.Equal("/tmp/test-tg.session", tg.SessionPath);
            Assert.Equal(AdapterStatus.Disconnected, tg.Status);
            Assert.False(tg.RequiresTwoFactorPassword);
            Assert.True(tg.Capabilities.SupportsGroups);
            Assert.True(tg.Capabilities.SupportsRecall);
            Assert.True(tg.Capabilities.SupportsReadReceipts);
            Assert.True(tg.Capabilities.SupportsMediaUpload);
            Assert.IsAssignableFrom<IInteractiveAuthAdapter>(tg);
        }

        [Fact]
        public void TelegramAdapterConfig_ParsesStringApiIdAndDefaultsToQr()
        {
            var cfg = TelegramAdapterConfig.Parse("""{"apiId":"987654","apiHash":"abcd"}""");
            Assert.Equal(987654, cfg.ApiId);
            Assert.Equal("abcd", cfg.ApiHash);
            Assert.Equal("qr", cfg.AuthMode);
            Assert.Null(cfg.PhoneNumber);
        }

        [Fact]
        public void GenerateQrDataUri_ProducesValidPngDataUri()
        {
            string uri = TelegramHubAdapter.GenerateQrDataUri("tg://login?token=unit_test_token");
            Assert.StartsWith("data:image/png;base64,", uri, StringComparison.Ordinal);

            string b64 = uri.Substring("data:image/png;base64,".Length);
            byte[] bytes = Convert.FromBase64String(b64);
            // PNG magic header: 89 50 4E 47 0D 0A 1A 0A
            Assert.True(bytes.Length > 32);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        }

        [Fact]
        public void ChatIdAndMessageIdFormattingAndParsing_RoundTrips()
        {
            string userChat = TelegramHubAdapter.FormatUserChatId(123);
            string groupChat = TelegramHubAdapter.FormatGroupChatId(456);
            string channelChat = TelegramHubAdapter.FormatChannelChatId(789);

            Assert.Equal("telegram:user:123", userChat);
            Assert.Equal("telegram:chat:456", groupChat);
            Assert.Equal("telegram:channel:789", channelChat);

            Assert.True(TelegramHubAdapter.TryParseChatId(userChat, out string uKind, out long uId));
            Assert.Equal("user", uKind);
            Assert.Equal(123, uId);

            Assert.True(TelegramHubAdapter.TryParseChatId(groupChat, out string gKind, out long gId));
            Assert.Equal("chat", gKind);
            Assert.Equal(456, gId);

            Assert.True(TelegramHubAdapter.TryParseChatId(channelChat, out string cKind, out long cId));
            Assert.Equal("channel", cKind);
            Assert.Equal(789, cId);

            Assert.False(TelegramHubAdapter.TryParseChatId("qq:group:123", out _, out _));

            Assert.Equal("telegram:42", TelegramHubAdapter.FormatMessageId(42));
            Assert.True(TelegramHubAdapter.TryParseMessageId("telegram:42", out int m1));
            Assert.Equal(42, m1);
            Assert.True(TelegramHubAdapter.TryParseMessageId("tgid:99", out int m2));
            Assert.Equal(99, m2);
            Assert.Equal(77, TelegramHubAdapter.ParseHistoryCursor("tgid:77"));
        }

        [Fact]
        public async Task AuthInputEndpoint_RequiresAuthentication()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-tg-endpoint-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hub:AllowLanOnly"] = "false"
                });

                var repo = new NoOpRepo();
                var mediaProxy = new MediaProxyService(tempDir, "test-secret");
                builder.Services.AddSingleton<IHubRepository>(repo);
                builder.Services.AddSingleton(new SecretBox("test-box-secret"));
                builder.Services.AddSingleton(new AdminAuthService(repo, "test-session-secret", "test-pass"));
                builder.Services.AddSingleton<HubRouterService>();
                builder.Services.AddSingleton(mediaProxy);
                builder.Services.AddSingleton<IHubMediaStore>(mediaProxy);

                var app = builder.Build();
                app.MapAdminEndpoints();
                await app.StartAsync();

                try
                {
                    var router = app.Services.GetRequiredService<HubRouterService>();
                    var tg = new TelegramHubAdapter(
                        new TelegramAdapterConfig { ApiId = 1, ApiHash = "hash", SessionPath = Path.Combine(tempDir, "tg.session") },
                        repo,
                        mediaProxy,
                        mediaProxy);
                    router.RegisterAdapter(tg);

                    string baseAddress = app.Services.GetRequiredService<IServer>()
                        .Features.Get<IServerAddressesFeature>()!.Addresses.First();
                    using var client = new HttpClient { BaseAddress = new Uri(baseAddress) };
                    var content = new StringContent("""{"password":"secret"}""", Encoding.UTF8, "application/json");
                    var unauthResp = await client.PostAsync("/setup/api/adapters/telegram/auth-input", content);
                    Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

                    var auth = app.Services.GetRequiredService<AdminAuthService>();
                    string cookieToken = auth.CreateSessionToken("admin");
                    var req = new HttpRequestMessage(HttpMethod.Post, "/setup/api/adapters/telegram/auth-input")
                    {
                        Content = new StringContent("""{"password":"my-2fa-password"}""", Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("Cookie", $"{AdminAuthService.SessionCookieName}={cookieToken}");
                    var authResp = await client.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);

                    var qrReq = new HttpRequestMessage(HttpMethod.Get, "/setup/api/qr/telegram");
                    qrReq.Headers.Add("Cookie", $"{AdminAuthService.SessionCookieName}={cookieToken}");
                    var qrResp = await client.SendAsync(qrReq);
                    Assert.Equal(HttpStatusCode.OK, qrResp.StatusCode);
                    string qrJson = await qrResp.Content.ReadAsStringAsync();
                    Assert.Contains("\"requires2FA\":false", qrJson, StringComparison.Ordinal);
                }
                finally
                {
                    await app.StopAsync();
                    await app.DisposeAsync();
                }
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
        public void MediaProxyService_CleanupPreservesDotSubdirSessionFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-tg-cache-" + Guid.NewGuid().ToString("N"));
            string tgDir = Path.Combine(tempDir, ".telegram");
            Directory.CreateDirectory(tgDir);
            string sessionFile = Path.Combine(tgDir, "telegram.session");
            string topDotFile = Path.Combine(tempDir, ".keep-me");

            try
            {
                File.WriteAllBytes(sessionFile, new byte[] { 1, 2, 3, 4 });
                File.WriteAllBytes(topDotFile, new byte[] { 5, 6, 7, 8 });
                File.SetLastWriteTimeUtc(sessionFile, DateTime.UtcNow.AddDays(-30));
                File.SetLastWriteTimeUtc(topDotFile, DateTime.UtcNow.AddDays(-30));

                // Constructing MediaProxyService runs MaybeCleanupCache(force: true)
                _ = new MediaProxyService(tempDir, "test-secret");

                Assert.True(File.Exists(sessionFile), "Dot-subdir Telegram session file must not be evicted by cache cleanup.");
                Assert.True(File.Exists(topDotFile), "Top-level dotfile must not be evicted by cache cleanup.");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
