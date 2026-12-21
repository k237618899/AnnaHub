using AnnaHub.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AnnaHub.Tests;

public sealed class ContractSerializationTests
{
    [Fact]
    public void HubRequest_Serializes_SnakeCase_Fields()
    {
        var req = new HubRequest
        {
            Id = "req-1",
            Action = "get_chats",
            Platform = HubPlatforms.All,
            Params = new JObject { ["limit"] = 50 }
        };

        var json = JsonConvert.SerializeObject(req);
        var obj = JObject.Parse(json);

        Assert.Equal("req-1", obj["id"]?.Value<string>());
        Assert.Equal("get_chats", obj["action"]?.Value<string>());
        Assert.Equal("all", obj["platform"]?.Value<string>());
        Assert.Equal(50, obj["params"]?["limit"]?.Value<int>());
    }

    [Fact]
    public void HubChatDto_Serializes_SnakeCase_Fields()
    {
        var dto = new HubChatDto
        {
            Platform = HubPlatforms.Qq,
            ChatId = "123456",
            ChatType = "group",
            Title = "Test Group",
            AvatarUrl = "https://example.com/a.png",
            LastMessageId = "msg-9",
            LastMessagePreview = "hello",
            LastMessageTime = 1700000000,
            UnreadCount = 3,
            IsPinned = true,
            IsMuted = false
        };

        var json = JsonConvert.SerializeObject(dto);
        var obj = JObject.Parse(json);

        Assert.Equal("qq", obj["platform"]?.Value<string>());
        Assert.Equal("123456", obj["chat_id"]?.Value<string>());
        Assert.Equal("group", obj["chat_type"]?.Value<string>());
        Assert.Equal("Test Group", obj["title"]?.Value<string>());
        Assert.Equal("https://example.com/a.png", obj["avatar_url"]?.Value<string>());
        Assert.Equal("msg-9", obj["last_message_id"]?.Value<string>());
        Assert.Equal("hello", obj["last_message_preview"]?.Value<string>());
        Assert.Equal(1700000000L, obj["last_message_time"]?.Value<long>());
        Assert.Equal(3, obj["unread_count"]?.Value<int>());
        Assert.True(obj["is_pinned"]?.Value<bool>());
        Assert.False(obj["is_muted"]?.Value<bool>());
    }

    [Fact]
    public void HubPageResult_Serializes_Optional_History_State()
    {
        var page = new HubPageResult<HubMessageDto>
        {
            Items = new List<HubMessageDto>(),
            HasMore = true,
            Complete = false,
            Retryable = true,
            Error = "History is still syncing."
        };

        var obj = JObject.Parse(JsonConvert.SerializeObject(page));

        Assert.True(obj["has_more"]!.Value<bool>());
        Assert.False(obj["complete"]!.Value<bool>());
        Assert.True(obj["retryable"]!.Value<bool>());
        Assert.Equal("History is still syncing.", obj["error"]!.Value<string>());
    }

    [Fact]
    public void HubPageResult_Omits_History_State_When_Not_Set()
    {
        var page = new HubPageResult<HubMessageDto> { Items = new List<HubMessageDto>() };

        var obj = JObject.Parse(JsonConvert.SerializeObject(page));

        Assert.Null(obj["complete"]);
        Assert.Null(obj["retryable"]);
        Assert.Null(obj["error"]);
    }
}
