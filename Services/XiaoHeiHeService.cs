using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamLuaManager.Models;

namespace SteamLuaManager.Services;

// 小黑盒 appid 查询源：入库与补名时按 AppID 取中文名、封面与发售日期。
// 搜索接口已加登录校验，名字搜索改由 SteamDbKeylolService 承担。
// 未公开接口，解析按缺字段即跳过处理；来源标注只写 app.log（LogService），不进窗口日志。
public sealed record HeiHeGame(int AppId, string Name, string CoverUrl, List<string> CoverCandidates, string ReleaseDate = "", string Type = "");

public static class XiaoHeiHeService
{
    private const string DetailUrl = "https://api.xiaoheihe.cn/game/get_game_infos/";

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };

    // 网页端的路径签名用固定字母表把路径/时间/nonce 混成 hkey，纯本地计算，不需要账号。
    private const string SignAlphabet = "AB45STUVWZEFGJ6CH01D237IXYPQRKLMN89";

    // appid 精确补位：按 AppID 查 base_infos，取中文名、封面与发售日期
    public static async Task<(string? Name, string? CoverUrl, string ReleaseDate)> GetGameDetailAsync(int appId, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(DetailUrl + "?" + BuildDetailQuery(appId), ct);
            if (!resp.IsSuccessStatusCode)
            {
                LogService.Warn(L.Get("LogCat_Home"), L.Get("Svc_HhDetailFail", appId, (int)resp.StatusCode));
                return (null, null, "");
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var r) ||
                r.ValueKind != JsonValueKind.Object ||
                !r.TryGetProperty("base_infos", out var infos) ||
                infos.ValueKind != JsonValueKind.Array)
            {
                LogService.Info(L.Get("LogCat_Home"), L.Get("Svc_HhDetailNoData", appId));
                return (null, null, "");
            }

            foreach (var item in infos.EnumerateArray())
            {
                if (!TryGetSteamAppId(item, out var id) || id != appId) continue;

                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) break;

                var cover = item.TryGetProperty("image", out var img) ? img.GetString() : null;
                var release = item.TryGetProperty("release_date", out var rd) && rd.ValueKind == JsonValueKind.String
                    ? rd.GetString() ?? "" : "";
                LogService.Info(L.Get("LogCat_Home"), L.Get("Svc_HhDetailHit", appId, name));
                return (name, string.IsNullOrWhiteSpace(cover) ? null : cover, release.Trim());
            }

            LogService.Info(L.Get("LogCat_Home"), L.Get("Svc_HhDetailNoData", appId));
            return (null, null, "");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Home"), L.Get("Svc_HhDetailError", appId, ex.Message));
            return (null, null, "");
        }
    }

    // 详情接口现在要求 hkey/_time/nonce 的路径签名，否则返回「非法请求」。
    // 其余是网页端默认带的平台参数，原样跟上
    private static string BuildDetailQuery(int appId)
    {
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var hkey = SignPath("/game/get_game_infos/", time, nonce);
        return string.Create(CultureInfo.InvariantCulture,
            $"appids={appId}&version=999.0.4&app=heybox&os_type=web&x_app=heybox_website&x_client_type=web&client_type=web&x_os_type=Windows&web_version=3.0&hkey={hkey}&_time={time}&nonce={nonce}");
    }

    // 照网页端 sign() 的算法：字母表映射 → 三路交错取前 20 位 → md5 摘要 →
    // 前 4 位按位混合算两位校验（末 2 位的码值也要算进去）→ 摘要前 5 位字母映射
    private static string SignPath(string path, long time, string nonce)
    {
        var normalized = "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries)) + "/";
        var seed = Interleave(
            MapChars((time + 1).ToString(CultureInfo.InvariantCulture), SignAlphabet[..^2]),
            MapChars(normalized, SignAlphabet),
            MapChars(nonce, SignAlphabet));
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(seed[..20]))).ToLowerInvariant();

        var a = digest[^6];
        var b = digest[^5];
        var c = digest[^4];
        var d = digest[^3];
        var mixed = new[]
        {
            Fg(a) ^ Hh(b) ^ Sf(c) ^ Nc(d),
            Nc(a) ^ Fg(b) ^ Hh(c) ^ Sf(d),
            Sf(a) ^ Nc(b) ^ Fg(c) ^ Hh(d),
            Hh(a) ^ Sf(b) ^ Nc(c) ^ Fg(d),
        };
        var checksum = (mixed.Sum() + digest[^2] + digest[^1]) % 100;
        return MapChars(digest[..5], SignAlphabet[..^4]) + checksum.ToString("D2", CultureInfo.InvariantCulture);
    }

    private static string MapChars(string value, string alphabet)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value) sb.Append(alphabet[ch % alphabet.Length]);
        return sb.ToString();
    }

    private static string Interleave(params string[] parts)
    {
        var max = parts.Max(p => p.Length);
        var sb = new StringBuilder(parts.Sum(p => p.Length));
        for (var i = 0; i < max; i++)
            foreach (var part in parts)
                if (i < part.Length) sb.Append(part[i]);
        return sb.ToString();
    }

    private static int P3(int e) => (e & 128) != 0 ? ((e << 1) ^ 27) & 255 : e << 1;
    private static int Nc(int e) => P3(e) ^ e;
    private static int Sf(int e) => Nc(P3(e));
    private static int Hh(int e) => Sf(Nc(P3(e)));
    private static int Fg(int e) => Hh(e) ^ Sf(e) ^ Nc(e);

    private static bool TryGetSteamAppId(JsonElement item, out int appId)
    {
        appId = 0;
        if (!item.TryGetProperty("steam_appid", out var sid)) return false;
        return sid.ValueKind switch
        {
            JsonValueKind.Number => sid.TryGetInt32(out appId) && appId > 0,
            JsonValueKind.String => int.TryParse(sid.GetString(), out appId) && appId > 0,
            _ => false,
        };
    }

    // 热门榜单接口按页返回，翻页拼满榜单池；深页条目同样固定不会跳变
    private const string RankUrl = "https://api.xiaoheihe.cn/game/web/all_recommend/games/?os_type=web&version=999.0.0&show_type=popular&limit={0}&offset={1}";

    // 热门池：并行拉多页拼起来，单页失败不影响其他页
    public static async Task<List<RankGame>> GetPopularPoolAsync(int total = 120, CancellationToken ct = default)
    {
        var pageTasks = new List<Task<List<RankGame>>>();
        for (var offset = 0; offset < total; offset += 30)
            pageTasks.Add(GetRankPageAsync(offset, Math.Min(30, total - offset), ct));
        var pages = await Task.WhenAll(pageTasks).ConfigureAwait(false);
        var seen = new HashSet<int>();
        var all = new List<RankGame>();
        foreach (var page in pages)
            foreach (var g in page)
                if (seen.Add(g.AppId))
                    all.Add(g);
        return all.Take(total).ToList();
    }

    private static async Task<List<RankGame>> GetRankPageAsync(int offset, int limit, CancellationToken ct)
    {
        var result = new List<RankGame>();
        try
        {
            using var resp = await _http.GetAsync(string.Format(RankUrl, limit, offset), ct);
            if (!resp.IsSuccessStatusCode)
            {
                LogService.Warn(L.Get("LogCat_Home"), L.Get("Svc_HhRankFail", (int)resp.StatusCode));
                return result;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("result", out var r) ||
                !r.TryGetProperty("list", out var list) ||
                list.ValueKind != JsonValueKind.Array)
            {
                LogService.Info(L.Get("LogCat_Home"), L.Get("Svc_HhRankNoResult"));
                return result;
            }
            foreach (var g in list.EnumerateArray())
            {
                try
                {
                    if (!TryGetRankAppId(g, out var appId)) continue;
                    var name = g.TryGetProperty("game_name", out var n) ? n.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name) && g.TryGetProperty("name", out var n2))
                        name = n2.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var cover = g.TryGetProperty("game_img", out var c) ? c.GetString() ?? "" : "";
                    var covers = new List<string>();
                    if (!string.IsNullOrWhiteSpace(cover)) covers.Add(cover);
                    var fallback = $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg";
                    if (!covers.Contains(fallback)) covers.Add(fallback);
                    long follow = 0;
                    if (g.TryGetProperty("follow_num", out var f))
                    {
                        if (f.ValueKind == JsonValueKind.Number) follow = f.GetInt64();
                        else if (f.ValueKind == JsonValueKind.String && long.TryParse(f.GetString(), out var fs)) follow = fs;
                    }
                    result.Add(new RankGame(appId, name, covers[0], covers, follow));
                    if (result.Count >= limit) break;
                }
                catch { }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Home"), L.Get("Svc_HhRankError", ex.Message));
        }
        return result;
    }

    private static bool TryGetRankAppId(JsonElement g, out int appId)
    {
        appId = 0;
        if (!g.TryGetProperty("appid", out var aid)) return false;
        if (aid.ValueKind == JsonValueKind.Number)
        {
            if (!aid.TryGetInt32(out appId) || appId <= 0) return false;
        }
        else if (aid.ValueKind == JsonValueKind.String)
        {
            if (!int.TryParse(aid.GetString(), out appId) || appId <= 0) return false;
        }
        else return false;
        return true;
    }
}
