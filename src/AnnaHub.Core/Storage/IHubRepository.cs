using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;

namespace AnnaHub.Core.Storage
{
    public sealed record AdapterConfigRecord(
        string Platform,
        bool Enabled,
        string ConfigJsonEncrypted,
        long UpdatedAtMs);

    public sealed record AdminAuthRecord(
        string PasswordHash,
        string Salt,
        long UpdatedAtMs);

    public sealed record PasskeyRecord(
        string CredentialId,
        string UserHandle,
        byte[] PublicKey,
        uint SignCount,
        string DeviceName,
        long CreatedAtMs);

    public sealed record UpsertMessageOutcome(
        bool Inserted,
        bool Updated,
        HubMessageDto Message);

    public interface IHubRepository
    {
        Task InitializeAsync(CancellationToken ct = default);

        Task UpsertChatAsync(HubChatDto chat, CancellationToken ct = default);
        Task<HubPageResult<HubChatDto>> ListChatsAsync(string? platform, string? cursor, int limit, CancellationToken ct = default);
        Task<bool> SetChatFlagsAsync(string platform, string chatId, bool? isPinned, bool? isMuted, CancellationToken ct = default);
        Task<bool> MarkChatReadAsync(string platform, string chatId, CancellationToken ct = default);
        Task<int?> IncrementChatUnreadAsync(string platform, string chatId, CancellationToken ct = default);

        Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto message, CancellationToken ct = default);
        Task<bool> ReplaceMessageIdAsync(string platform, string chatId, string oldMessageId, string newMessageId, long? newTimestamp = null, CancellationToken ct = default);
        Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string platform, string chatId, string? cursor, int limit, CancellationToken ct = default);
        Task<HubPageResult<HubMessageDto>> SearchMessagesAsync(string? platform, string? chatId, string query, string? cursor, int limit, CancellationToken ct = default);

        Task UpsertContactsAsync(string platform, IReadOnlyList<HubContactDto> contacts, CancellationToken ct = default);
        Task<IReadOnlyList<HubContactDto>> ListContactsAsync(string? platform, CancellationToken ct = default);

        Task UpsertGroupsAsync(string platform, IReadOnlyList<HubGroupDto> groups, CancellationToken ct = default);
        Task<IReadOnlyList<HubGroupDto>> ListGroupsAsync(string? platform, CancellationToken ct = default);

        Task SaveAdapterConfigAsync(AdapterConfigRecord config, CancellationToken ct = default);
        Task<IReadOnlyList<AdapterConfigRecord>> GetAdapterConfigsAsync(CancellationToken ct = default);
        Task<bool> DeleteAdapterConfigAsync(string platform, CancellationToken ct = default);

        Task<AdminAuthRecord?> GetAdminAuthAsync(CancellationToken ct = default);
        Task SaveAdminAuthAsync(AdminAuthRecord auth, CancellationToken ct = default);

        Task SavePasskeyAsync(PasskeyRecord passkey, CancellationToken ct = default);
        Task<IReadOnlyList<PasskeyRecord>> ListPasskeysAsync(CancellationToken ct = default);
        Task<bool> UpdatePasskeySignCountAsync(string credentialId, uint signCount, CancellationToken ct = default);
        Task<bool> DeletePasskeyAsync(string credentialId, CancellationToken ct = default);
    }
}
