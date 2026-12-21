using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AnnaHub.Contracts
{
    public static class HubPlatforms
    {
        public const string All = "all";
        public const string Qq = "qq";
        public const string Teams = "teams";
        public const string WhatsApp = "whatsapp";
        public const string Line = "line";
        public const string Telegram = "telegram";
    }

    public sealed class HubRequest
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("action")]
        public string Action { get; set; }

        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("params")]
        public JObject Params { get; set; }
    }

    public sealed class HubResponse
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("ok")]
        public bool Ok { get; set; }

        [JsonProperty("data")]
        public JToken Data { get; set; }

        [JsonProperty("error")]
        public string Error { get; set; }
    }

    public sealed class HubEvent
    {
        [JsonProperty("event")]
        public string Event { get; set; }

        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("timestamp")]
        public long Timestamp { get; set; }

        [JsonProperty("data")]
        public JToken Data { get; set; }
    }

    public sealed class HubCapabilities
    {
        [JsonProperty("supports_groups")]
        public bool SupportsGroups { get; set; }

        [JsonProperty("supports_threads")]
        public bool SupportsThreads { get; set; }

        [JsonProperty("supports_reactions")]
        public bool SupportsReactions { get; set; }

        [JsonProperty("supports_recall")]
        public bool SupportsRecall { get; set; }

        [JsonProperty("supports_typing")]
        public bool SupportsTyping { get; set; }

        [JsonProperty("supports_read_receipts")]
        public bool SupportsReadReceipts { get; set; }

        [JsonProperty("supports_media_upload")]
        public bool SupportsMediaUpload { get; set; }
    }

    public sealed class HubPlatformInfo
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("display_name")]
        public string DisplayName { get; set; }

        [JsonProperty("connected")]
        public bool Connected { get; set; }

        [JsonProperty("self_id")]
        public string SelfId { get; set; }

        [JsonProperty("self_name")]
        public string SelfName { get; set; }

        [JsonProperty("capabilities")]
        public HubCapabilities Capabilities { get; set; }
    }

    public sealed class HubChatDto
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("chat_id")]
        public string ChatId { get; set; }

        [JsonProperty("chat_type")]
        public string ChatType { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("avatar_url")]
        public string AvatarUrl { get; set; }

        [JsonProperty("last_message_id")]
        public string LastMessageId { get; set; }

        [JsonProperty("last_message_preview")]
        public string LastMessagePreview { get; set; }

        [JsonProperty("last_message_time")]
        public long LastMessageTime { get; set; }

        [JsonProperty("unread_count")]
        public int UnreadCount { get; set; }

        [JsonProperty("is_pinned")]
        public bool IsPinned { get; set; }

        [JsonProperty("is_muted")]
        public bool IsMuted { get; set; }
    }

    public sealed class HubSegmentDto
    {
        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }

        [JsonProperty("url")]
        public string Url { get; set; }

        [JsonProperty("file_id")]
        public string FileId { get; set; }

        [JsonProperty("file_name")]
        public string FileName { get; set; }

        [JsonProperty("mime_type")]
        public string MimeType { get; set; }

        [JsonProperty("file_size")]
        public long? FileSize { get; set; }

        [JsonProperty("target_id")]
        public string TargetId { get; set; }

        [JsonProperty("target_name")]
        public string TargetName { get; set; }

        [JsonProperty("raw")]
        public JToken Raw { get; set; }
    }

    public sealed class HubMessageDto
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("chat_id")]
        public string ChatId { get; set; }

        [JsonProperty("message_id")]
        public string MessageId { get; set; }

        [JsonProperty("sender_id")]
        public string SenderId { get; set; }

        [JsonProperty("sender_name")]
        public string SenderName { get; set; }

        [JsonProperty("sender_avatar_url")]
        public string SenderAvatarUrl { get; set; }

        [JsonProperty("timestamp")]
        public long Timestamp { get; set; }

        [JsonProperty("reply_to_message_id")]
        public string ReplyToMessageId { get; set; }

        [JsonProperty("is_outgoing")]
        public bool IsOutgoing { get; set; }

        [JsonProperty("is_recalled")]
        public bool IsRecalled { get; set; }

        [JsonProperty("segments")]
        public List<HubSegmentDto> Segments { get; set; }
    }

    public sealed class HubContactDto
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("user_id")]
        public string UserId { get; set; }

        [JsonProperty("display_name")]
        public string DisplayName { get; set; }

        [JsonProperty("remark")]
        public string Remark { get; set; }

        [JsonProperty("avatar_url")]
        public string AvatarUrl { get; set; }

        [JsonProperty("category_name")]
        public string CategoryName { get; set; }

        [JsonProperty("category_order")]
        public int CategoryOrder { get; set; }
    }

    public sealed class HubGroupDto
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("group_id")]
        public string GroupId { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("avatar_url")]
        public string AvatarUrl { get; set; }

        [JsonProperty("member_count")]
        public int MemberCount { get; set; }
    }

    public sealed class HubPageResult<T>
    {
        [JsonProperty("items")]
        public List<T> Items { get; set; }

        [JsonProperty("next_cursor")]
        public string NextCursor { get; set; }

        [JsonProperty("has_more")]
        public bool HasMore { get; set; }

        /// <summary>
        /// Optional history delivery state. Null means the adapter does not report it
        /// (non-history pages and legacy adapters keep their existing wire shape).
        /// </summary>
        [JsonProperty("complete", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Complete { get; set; }

        /// <summary>True when the caller may retry the same history request later.</summary>
        [JsonProperty("retryable", NullValueHandling = NullValueHandling.Ignore)]
        public bool? Retryable { get; set; }

        /// <summary>Safe, user-presentable reason when remote history was incomplete.</summary>
        [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
        public string Error { get; set; }
    }

    public sealed class AdapterRegisterPayload
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("display_name")]
        public string DisplayName { get; set; }

        [JsonProperty("self_id")]
        public string SelfId { get; set; }

        [JsonProperty("self_name")]
        public string SelfName { get; set; }

        [JsonProperty("capabilities")]
        public HubCapabilities Capabilities { get; set; }
    }

    public sealed class AdapterEventPayload
    {
        [JsonProperty("platform")]
        public string Platform { get; set; }

        [JsonProperty("event")]
        public string Event { get; set; }

        [JsonProperty("timestamp")]
        public long Timestamp { get; set; }

        [JsonProperty("data")]
        public JToken Data { get; set; }
    }

    public sealed class AdapterCallRequest
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("action")]
        public string Action { get; set; }

        [JsonProperty("params")]
        public JObject Params { get; set; }
    }
}
