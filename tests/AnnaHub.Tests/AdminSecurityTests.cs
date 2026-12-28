using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class AdminSecurityTests
    {
        private sealed class InMemoryAdminRepo : IHubRepository
        {
            public AdminAuthRecord? AdminAuth { get; private set; }
            public List<PasskeyRecord> Passkeys { get; } = new();

            public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default) => Task.CompletedTask;
            public Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubChatDto> { Items = new List<HubChatDto>(), NextCursor = null, HasMore = false });
            public Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default) => Task.FromResult(true);
            public Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult(true);
            public Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default) => Task.FromResult<int?>(1);
            public Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default)
                => Task.FromResult(new UpsertMessageOutcome(true, false, message));
            public Task<bool> ReplaceMessageIdAsync(string platform, string chatId, string oldMessageId, string newMessageId, long? newTimestamp = null, CancellationToken ct = default)
                => Task.FromResult(true);
            public Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string platform, string chatId, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>(), NextCursor = null, HasMore = false });
            public Task<HubPageResult<HubMessageDto>> SearchMessagesAsync(string? platform, string? chatId, string query, string? cursor, int limit, CancellationToken ct = default)
                => Task.FromResult(new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>(), NextCursor = null, HasMore = false });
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
            public Task<AdminAuthRecord?> GetAdminAuthAsync(CancellationToken ct = default) => Task.FromResult(AdminAuth);
            public Task SaveAdminAuthAsync(AdminAuthRecord auth, CancellationToken ct = default)
            {
                AdminAuth = auth;
                return Task.CompletedTask;
            }
            public Task SavePasskeyAsync(PasskeyRecord passkey, CancellationToken ct = default)
            {
                Passkeys.Add(passkey);
                return Task.CompletedTask;
            }
            public Task<IReadOnlyList<PasskeyRecord>> ListPasskeysAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<PasskeyRecord>>(Passkeys);
            public Task<bool> UpdatePasskeySignCountAsync(string credentialId, uint signCount, CancellationToken ct = default)
                => Task.FromResult(true);
            public Task<bool> DeletePasskeyAsync(string credentialId, CancellationToken ct = default)
                => Task.FromResult(true);
        }

        [Fact]
        public void AdminLanFilter_BlocksWanWithSpoofedXForwardedFor()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
            ctx.Request.Headers["X-Forwarded-For"] = "127.0.0.1";

            Assert.False(AdminLanFilter.IsLanRequest(ctx, allowLanOnly: true));
            Assert.True(AdminLanFilter.IsLanRequest(ctx, allowLanOnly: false));
        }

        [Fact]
        public void AdminLanFilter_AllowsRfc1918AndLoopback_AndRespectsTrustedProxy()
        {
            string[] lanIps = { "127.0.0.1", "::1", "10.0.0.5", "172.16.5.4", "192.168.1.10", "fc00::1", "fe80::1" };
            foreach (string ip in lanIps)
            {
                var ctx = new DefaultHttpContext();
                ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                Assert.True(AdminLanFilter.IsLanRequest(ctx, allowLanOnly: true), $"Expected {ip} to be allowed");
            }

            var trusted = new HashSet<IPAddress> { IPAddress.Loopback };
            var proxiedWan = new DefaultHttpContext();
            proxiedWan.Connection.RemoteIpAddress = IPAddress.Loopback;
            proxiedWan.Request.Headers["X-Forwarded-For"] = "203.0.113.50";
            Assert.False(AdminLanFilter.IsLanRequest(proxiedWan, allowLanOnly: true, trusted));

            var proxiedLan = new DefaultHttpContext();
            proxiedLan.Connection.RemoteIpAddress = IPAddress.Loopback;
            proxiedLan.Request.Headers["X-Forwarded-For"] = "192.168.1.50";
            Assert.True(AdminLanFilter.IsLanRequest(proxiedLan, allowLanOnly: true, trusted));
        }

        [Fact]
        public async Task AdminAuthService_VerifiesPbkdf2AndRejectsTamperedSession()
        {
            var repo = new InMemoryAdminRepo();
            var auth = new AdminAuthService(repo, sessionSecret: "unit-test-secret", bootstrapPassword: "super-secret-password");

            Assert.False(await auth.VerifyOrBootstrapPasswordAsync("wrong-password"));
            Assert.True(await auth.VerifyOrBootstrapPasswordAsync("super-secret-password"));
            Assert.NotNull(repo.AdminAuth);

            string token = auth.CreateSessionToken("admin");
            Assert.True(auth.ValidateSessionToken(token));

            string[] parts = token.Split('.');
            Assert.Equal(2, parts.Length);

            string tamperedSig = parts[0] + "." + (parts[1][0] == 'a' ? 'b' : 'a') + parts[1][1..];
            Assert.False(auth.ValidateSessionToken(tamperedSig));

            string tamperedPayload = (parts[0][0] == 'a' ? 'b' : 'a') + parts[0][1..] + "." + parts[1];
            Assert.False(auth.ValidateSessionToken(tamperedPayload));
        }
    }
}
