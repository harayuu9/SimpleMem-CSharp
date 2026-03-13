using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SimpleMem.SlackCollector;

internal sealed class SlackClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _rateLimiter = new(1, 1);
    private DateTimeOffset _nextAllowed = DateTimeOffset.MinValue;

    private readonly Dictionary<string, string> _userCache = new();

    public SlackClient(string botToken, ILogger logger)
    {
        _logger = logger;
        _http = new HttpClient
        {
            BaseAddress = new Uri("https://slack.com/api/")
        };
        _http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", botToken);
    }

    public void Dispose()
    {
        _rateLimiter.Dispose();
        _http.Dispose();
    }

    private async Task<T> CallAsync<T>(string endpoint, Dictionary<string, string>? query, CancellationToken ct)
        where T : SlackResponse
    {
        var maxRetries = 3;
        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            await _rateLimiter.WaitAsync(ct);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (_nextAllowed > now)
                {
                    var delay = _nextAllowed - now;
                    _logger.LogDebug("Rate limit: waiting {Delay}ms", delay.TotalMilliseconds);
                    await Task.Delay(delay, ct);
                }

                var url = endpoint;
                if (query is { Count: > 0 })
                {
                    var pairs = query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}");
                    url = $"{endpoint}?{string.Join("&", pairs)}";
                }

                var response = await _http.GetAsync(url, ct);
                _nextAllowed = DateTimeOffset.UtcNow.AddMilliseconds(1200);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds
                                     ?? (response.Headers.TryGetValues("Retry-After", out var vals)
                                         ? double.Parse(vals.First(), CultureInfo.InvariantCulture)
                                         : 30);
                    _logger.LogWarning("Rate limited (429). Retry after {Seconds}s (attempt {Attempt}/{Max})",
                        retryAfter, attempt + 1, maxRetries);
                    _nextAllowed = DateTimeOffset.UtcNow.AddSeconds(retryAfter);
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var json = await response.Content.ReadAsStringAsync(ct);
                var result = JsonSerializer.Deserialize<T>(json)
                             ?? throw new InvalidOperationException($"Failed to deserialize response from {endpoint}");

                if (!result.Ok)
                {
                    var message = $"Slack API error on {endpoint}: {result.Error}";
                    if (result.Error == "missing_scope")
                        message += $"\n  必要なスコープ: {result.Needed}\n  現在のスコープ: {result.Provided}";
                    throw new InvalidOperationException(message);
                }

                return result;
            }
            finally
            {
                _rateLimiter.Release();
            }
        }

        throw new InvalidOperationException($"Slack API call to {endpoint} failed after {maxRetries} retries");
    }

    public async IAsyncEnumerable<SlackChannel> ListChannelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var query = new Dictionary<string, string>
            {
                ["types"] = "public_channel,private_channel",
                ["exclude_archived"] = "true",
                ["limit"] = "200"
            };
            if (!string.IsNullOrEmpty(cursor))
                query["cursor"] = cursor;

            var response = await CallAsync<ConversationsListResponse>("conversations.list", query, ct);

            foreach (var channel in response.Channels)
            {
                if (channel.IsMember && !channel.IsArchived)
                    yield return channel;
            }

            cursor = response.ResponseMetadata?.NextCursor;
        } while (!string.IsNullOrEmpty(cursor));
    }

    public async IAsyncEnumerable<SlackMessage> GetChannelHistoryAsync(
        string channelId, string? oldest, string? latest,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var query = new Dictionary<string, string>
            {
                ["channel"] = channelId,
                ["limit"] = "200"
            };
            if (oldest is not null) query["oldest"] = oldest;
            if (latest is not null) query["latest"] = latest;
            if (!string.IsNullOrEmpty(cursor)) query["cursor"] = cursor;

            var response = await CallAsync<ConversationsHistoryResponse>("conversations.history", query, ct);

            foreach (var msg in response.Messages)
                yield return msg;

            cursor = response.HasMore ? response.ResponseMetadata?.NextCursor : null;
        } while (!string.IsNullOrEmpty(cursor));
    }

    public async IAsyncEnumerable<SlackMessage> GetThreadRepliesAsync(
        string channelId, string threadTs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var query = new Dictionary<string, string>
            {
                ["channel"] = channelId,
                ["ts"] = threadTs,
                ["limit"] = "200"
            };
            if (!string.IsNullOrEmpty(cursor)) query["cursor"] = cursor;

            var response = await CallAsync<ConversationsRepliesResponse>("conversations.replies", query, ct);

            foreach (var msg in response.Messages)
            {
                // Skip the parent message (first reply has ts == thread_ts)
                if (msg.Ts == threadTs)
                    continue;
                yield return msg;
            }

            cursor = response.HasMore ? response.ResponseMetadata?.NextCursor : null;
        } while (!string.IsNullOrEmpty(cursor));
    }

    public async Task<string> ResolveUserNameAsync(string userId, CancellationToken ct)
    {
        if (_userCache.TryGetValue(userId, out var cached))
            return cached;

        try
        {
            var response = await CallAsync<UsersInfoResponse>("users.info",
                new Dictionary<string, string> { ["user"] = userId }, ct);

            var profile = response.User?.Profile;
            var name = !string.IsNullOrWhiteSpace(profile?.DisplayName)
                ? profile.DisplayName
                : !string.IsNullOrWhiteSpace(profile?.RealName)
                    ? profile.RealName
                    : userId;

            _userCache[userId] = name;
            return name;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve user {UserId}, using raw ID", userId);
            _userCache[userId] = userId;
            return userId;
        }
    }
}
