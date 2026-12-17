using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamLuaManager.Services;

// SteamQD.CLI 单次运行的结果：本地提出来的数量，以及比对后服务器缺少（已上传）的数量
public sealed record KeyShareResult(
    bool Ok,
    string? Error,
    int LocalKeys,
    int LocalTokens,
    int UploadedKeys,
    int UploadedTokens);

// 分享本地密钥：把官方 SteamQD.CLI 放在系统临时目录（有就用，没有才下载），
// 它自己会读本地 config.vdf / appinfo.vdf，与云端全量比对后只上传服务器缺少的密钥
public static class KeyShareService
{
    private const string CliUrl = "https://api.993499094.xyz/release/SteamQD.CLI.exe";

    private static readonly Regex LocalExtractRegex = new(
        @"Steam 本地提取:\s*(\d+)\s*Keys,\s*(\d+)\s*Tokens", RegexOptions.Compiled);
    private static readonly Regex ServerKeyCountRegex = new(
        @"获取成功，共\s*(\d+)\s*个密钥", RegexOptions.Compiled);
    private static readonly Regex ServerTokenCountRegex = new(
        @"获取成功，共\s*(\d+)\s*个\s*Tokens", RegexOptions.Compiled);

    // 临时目录里的 CLI 路径：存在就直接用，没有才下载
    public static string CliPath =>
        Path.Combine(Path.GetTempPath(), "FluentSteamLua", "SteamQD.CLI.exe");

    public static async Task<KeyShareResult> ShareAsync(
        IHttpClientProvider http, Action<string>? log = null, CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(CliPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CliPath)!);
                log?.Invoke(L.Get("Share_DownloadingCliLog"));
                var bytes = await http.SendWithProxyRetryAsync(
                    "key-share-cli", TimeSpan.FromSeconds(120),
                    client => client.GetByteArrayAsync(CliUrl, ct),
                    HttpHeaderHelper.ConfigureBrowser, maxAttempts: 2);
                await File.WriteAllBytesAsync(CliPath, bytes, ct);
            }

            var runDir = Path.GetDirectoryName(CliPath)!;
            var diffPath = Path.Combine(runDir, "diff.json");
            try { File.Delete(diffPath); } catch { }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));

            var psi = new ProcessStartInfo
            {
                FileName = CliPath,
                Arguments = $"-o \"{diffPath}\"",
                WorkingDirectory = runDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("SteamQD.CLI failed to start");
            var outTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var stderr = await errTask;
            var stdout = await outTask;

            if (process.ExitCode != 0)
                return Fail(L.Get("Share_CliExitError", process.ExitCode));

            var lm = LocalExtractRegex.Match(stderr);
            var km = ServerKeyCountRegex.Match(stderr);
            var tm = ServerTokenCountRegex.Match(stderr);
            if (!lm.Success || !km.Success || !tm.Success || !File.Exists(diffPath))
                return Fail(L.Get("Share_UnexpectedOutput", Clip(stderr + " " + stdout)));

            var localKeys = int.Parse(lm.Groups[1].Value);
            var localTokens = int.Parse(lm.Groups[2].Value);
            var serverKeys = int.Parse(km.Groups[1].Value);
            var serverTokens = int.Parse(tm.Groups[1].Value);

            int newKeys, newTokens;
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(diffPath, ct)))
            {
                newKeys = doc.RootElement.TryGetProperty("new_keys", out var nk) && nk.ValueKind == JsonValueKind.Object
                    ? nk.EnumerateObject().Count() : 0;
                newTokens = doc.RootElement.TryGetProperty("new_tokens", out var nt) && nt.ValueKind == JsonValueKind.Object
                    ? nt.EnumerateObject().Count() : 0;
            }

            // CLI 的 new_keys 是本地缺、要从服务器补的（全量 - 重叠）；反过来
            // 本地有而服务器没有的，就是这次比对后上传的部分
            var overlapKeys = Math.Clamp(serverKeys - newKeys, 0, localKeys);
            var overlapTokens = Math.Clamp(serverTokens - newTokens, 0, localTokens);
            return new KeyShareResult(true, null, localKeys, localTokens,
                localKeys - overlapKeys, localTokens - overlapTokens);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail(L.Get("Share_Timeout"));
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static KeyShareResult Fail(string error) => new(false, error, 0, 0, 0, 0);

    private static string Clip(string s) => s.Length <= 300 ? s.Trim() : s[^300..].Trim();
}
