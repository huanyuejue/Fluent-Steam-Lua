using System.Net.Http;
using System.Text.Json;

namespace SteamLuaManager.Services;

// 探测当前出口 IP 是否在中国大陆：启动时按地区选镜像加速源默认值。
// 多个公开接口依次试，任一个返回国家码就采纳；全部失败返回 null，调用方保持原设置
internal static class IpRegionDetector
{
    private static readonly (string Url, Func<string, string?> Parse)[] Probes =
    {
        ("https://www.cloudflare.com/cdn-cgi/trace", ParseCloudflareTrace),
        ("https://ipinfo.io/country", text => text.Trim()),
        ("https://ipapi.co/country/", text => text.Trim()),
        ("http://ip-api.com/json/?fields=countryCode", ParseCountryCodeJson),
    };

    public static async Task<bool?> IsMainlandChinaAsync(IHttpClientProvider http)
    {
        foreach (var (url, parse) in Probes)
        {
            try
            {
                var text = await http.SendWithProxyRetryAsync(
                    "ip-region", TimeSpan.FromSeconds(6),
                    client => client.GetStringAsync(url),
                    HttpHeaderHelper.ConfigureApp, maxAttempts: 1);
                var country = parse(text)?.Trim();
                // 正常是国家码两位（如 CN / US）；被劫持的 200 拦截页等垃圾文本不算数，换下一个接口
                if (country is { Length: 2 })
                    return country.Equals("CN", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
        }
        return null;
    }

    // cloudflare trace 是纯文本，一行一个键值
    private static string? ParseCloudflareTrace(string text)
    {
        foreach (var line in text.Split('\n'))
            if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                return line[4..].Trim();
        return null;
    }

    private static string? ParseCountryCodeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("countryCode", out var code) ? code.GetString() : null;
        }
        catch { return null; }
    }
}
