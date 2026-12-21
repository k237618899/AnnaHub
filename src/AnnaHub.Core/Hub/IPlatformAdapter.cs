using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Core.Hub
{
    public enum AdapterStatus
    {
        Disconnected,
        Connecting,
        QrRequired,
        Connected,
        Error
    }

    public sealed class HubAdapterEvent : EventArgs
    {
        public string Platform { get; init; } = string.Empty;
        public string Event { get; init; } = string.Empty;
        public long Timestamp { get; init; }
        public JToken? Data { get; init; }
    }

    public sealed record AdapterMediaResult(
        byte[] Data,
        string MimeType,
        string? FileName = null);

    public interface IInteractiveAuthAdapter
    {
        bool RequiresTwoFactorPassword { get; }
        string? AuthPrompt { get; }
        void SubmitTwoFactorPassword(string password);
        void SubmitVerificationCode(string code);
    }

    public interface IPlatformAdapter
    {
        string Platform { get; }
        string DisplayName { get; }
        string? SelfId { get; }
        string? SelfDisplayName { get; }
        HubCapabilities Capabilities { get; }
        AdapterStatus Status { get; }
        string? QrCodeData { get; }

        event EventHandler<HubAdapterEvent>? EventReceived;

        Task StartAsync(CancellationToken ct = default);
        Task StopAsync(CancellationToken ct = default);

        Task<HubMessageDto> SendMessageAsync(
            string chatId,
            IReadOnlyList<HubSegmentDto> segments,
            string? replyToMessageId = null,
            string? clientMsgId = null,
            CancellationToken ct = default);

        Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(
            string chatId,
            string? cursor,
            int limit,
            CancellationToken ct = default);

        Task<AdapterMediaResult?> FetchMediaAsync(
            string mediaIdOrUrl,
            CancellationToken ct = default);

        Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default);

        Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default);

        Task SyncDirectoryAsync(CancellationToken ct = default);

        Task<IReadOnlyList<string>> FetchCustomStickersAsync(int count = 48, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        Task<HubMessageDto?> FetchMessageAsync(string chatId, string messageId, CancellationToken ct = default)
            => Task.FromResult<HubMessageDto?>(null);

        Task<string?> ResolveMediaUrlAsync(string resourceId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        Task<string?> ResolveFileUrlAsync(string chatId, string fileId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        Task<IReadOnlyList<HubMessageDto>> FetchForwardMessagesAsync(string forwardId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<HubMessageDto>>(Array.Empty<HubMessageDto>());
    }
}
