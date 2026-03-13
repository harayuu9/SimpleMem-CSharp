using System.Text.Json.Serialization;

namespace SimpleMem.SlackCollector;

internal class SlackResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("needed")]
    public string? Needed { get; set; }

    [JsonPropertyName("provided")]
    public string? Provided { get; set; }

    [JsonPropertyName("response_metadata")]
    public SlackResponseMetadata? ResponseMetadata { get; set; }
}

internal sealed class SlackResponseMetadata
{
    [JsonPropertyName("next_cursor")]
    public string? NextCursor { get; set; }
}

internal sealed class ConversationsListResponse : SlackResponse
{
    [JsonPropertyName("channels")]
    public List<SlackChannel> Channels { get; set; } = [];
}

internal sealed class ConversationsHistoryResponse : SlackResponse
{
    [JsonPropertyName("messages")]
    public List<SlackMessage> Messages { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

internal sealed class ConversationsRepliesResponse : SlackResponse
{
    [JsonPropertyName("messages")]
    public List<SlackMessage> Messages { get; set; } = [];

    [JsonPropertyName("has_more")]
    public bool HasMore { get; set; }
}

internal sealed class UsersInfoResponse : SlackResponse
{
    [JsonPropertyName("user")]
    public SlackUser? User { get; set; }
}

internal sealed class SlackChannel
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("is_member")]
    public bool IsMember { get; set; }

    [JsonPropertyName("is_archived")]
    public bool IsArchived { get; set; }
}

internal sealed class SlackMessage
{
    [JsonPropertyName("user")]
    public string? User { get; set; }

    [JsonPropertyName("bot_id")]
    public string? BotId { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("ts")]
    public string Ts { get; set; } = "";

    [JsonPropertyName("thread_ts")]
    public string? ThreadTs { get; set; }

    [JsonPropertyName("reply_count")]
    public int? ReplyCount { get; set; }

    [JsonPropertyName("subtype")]
    public string? Subtype { get; set; }
}

internal sealed class SlackUser
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("profile")]
    public SlackProfile Profile { get; set; } = new();
}

internal sealed class SlackProfile
{
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("real_name")]
    public string? RealName { get; set; }
}
