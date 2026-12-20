using System.Net;
using System.Net.Http;

namespace SteamLuaManager.Services;

// GitHub REST API 匿名请求每小时只有 60 次额度。超额后返回 403/429，且 x-ratelimit-remaining 为 0，
// 在这里翻成一句能直接照做的提示，别把原始状态码丢给用户
internal static class GitHubRateLimit
{
    // 拉 release JSON 的共用入口：限流时抛 InvalidOperationException（不是 HttpRequestException，
    // 这样 HttpClientProvider 不会把它当连接故障再重试），其它非成功状态仍走 EnsureSuccessStatusCode
    public static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken ct = default)
    {
        using var response = await client.GetAsync(url, ct);
        if (IsLimited(response))
            throw new InvalidOperationException(L.Get("GitHub_RateLimitExceeded"));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static bool IsLimited(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)) return false;
        if (response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining))
            return string.Equals(remaining.FirstOrDefault()?.Trim(), "0", StringComparison.Ordinal);
        // 少数代理会吞掉响应头，退回按 GitHub 403 的原因短语（rate limit exceeded）识别
        return (response.ReasonPhrase ?? string.Empty).Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }
}
