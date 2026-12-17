using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SteamLuaManager.Models;

namespace SteamLuaManager.Services;

/// <summary>
/// 提取调度器（主进程侧）：启动 --ticket-worker 子进程执行 steamclient 原生提取，
/// 通过临时 JSON 文件回收票据（base64），并原子落盘到 cache\denuvo\{appid}\tickets.txt。
/// </summary>
public sealed class SteamTicketExtractor
{
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(45);
    private static readonly Regex AcfNameRegex = new(
        @"^\s*""name""\s+""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly ISteamPathService _steamPathService;
    private readonly ISettingsService _settingsService;

    // appinfo.vdf 解析结果缓存（按文件最后写入时间失效，避免每次提取重复解析）
    private string? _cachedAppInfoPath;
    private DateTime _cachedAppInfoTime;
    private Dictionary<uint, string>? _cachedAppInfoNames;

    public SteamTicketExtractor(ISteamPathService steamPathService, ISettingsService settingsService)
    {
        _steamPathService = steamPathService;
        _settingsService = settingsService;
    }

    public string GetDefaultTicketsPath(uint appId)
        => Path.Combine(AppContext.BaseDirectory, "cache", "denuvo",
            appId.ToString(CultureInfo.InvariantCulture), "tickets.txt");

    public async Task<TicketExtractionResult> ExtractAsync(uint appId, CancellationToken ct = default)
    {
        if (!Environment.Is64BitProcess)
            throw new InvalidOperationException(L.Get("Ticket_ExtractNeed64"));

        if (!IsSteamRunning())
            throw new InvalidOperationException(L.Get("Ticket_StartSteam"));

        var resultFile = Path.Combine(Path.GetTempPath(), $"steam_lua_ticket_{appId}_{Guid.NewGuid():N}.json");
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? "SteamLuaManager.exe",
                WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--ticket-worker");
            psi.ArgumentList.Add(appId.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(resultFile);
            psi.ArgumentList.Add(_settingsService.Load().EnableLogging ? "1" : "0");

            process = Process.Start(psi)
                ?? throw new InvalidOperationException(L.Get("Ticket_SpawnFailed"));

            await process.WaitForExitAsync(ct).WaitAsync(WorkerTimeout, ct);
            var exitCode = process.ExitCode;
            process.Dispose();
            process = null; // 正常退出，已释放句柄

            LogService.Info(L.Get("LogCat_Extract"),
                L.Get("Ticket_WorkerExit", exitCode, File.Exists(resultFile), resultFile));

            if (!File.Exists(resultFile))
                throw new InvalidOperationException(
                    L.Get("Ticket_WorkerCrash", exitCode, L.Get("LogCat_Extract")));

            TicketWorkerResult? result;
            try
            {
                result = JsonSerializer.Deserialize<TicketWorkerResult>(
                    await File.ReadAllTextAsync(resultFile, ct));
            }
            catch (JsonException ex)
            {
                LogService.Error(L.Get("LogCat_Extract"), L.Get("Ticket_ResultCorruptLog", ex.Message));
                throw new InvalidOperationException(L.Get("Ticket_ResultCorrupt"));
            }

            if (result == null)
                throw new InvalidOperationException(L.Get("Ticket_EmptyResult"));
            if (!result.Ok)
                throw new InvalidOperationException(result.ErrorMessage ?? L.Get("Ticket_Failed"));
            if (string.IsNullOrEmpty(result.AppTicketBase64))
                throw new InvalidOperationException(L.Get("Ticket_NoAppTicket"));
            if (string.IsNullOrEmpty(result.ETicketBase64))
                throw new InvalidOperationException(L.Get("Ticket_NoEticket"));

            var appTicket = Convert.FromBase64String(result.AppTicketBase64);
            var eticket = Convert.FromBase64String(result.ETicketBase64);
            if (appTicket.Length < 20)
            {
                Array.Clear(appTicket);
                throw new InvalidOperationException(L.Get("Ticket_AppTicketInvalid"));
            }

            var steamId = BitConverter.ToUInt64(appTicket, 8);
            var gameName = GetLocalGameName(appId);
            var outputPath = WriteTicketsFile(appId, gameName, appTicket, eticket);

            var ticket = new TicketData(appId, steamId, appTicket, eticket, outputPath);
            Array.Clear(appTicket);
            Array.Clear(eticket);
            return new TicketExtractionResult(ticket, outputPath, null);
        }
        catch (TimeoutException)
        {
            LogService.Error(L.Get("LogCat_Extract"), L.Get("Ticket_TimeoutLog"));
            throw new InvalidOperationException(L.Get("Ticket_Timeout"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(); } catch { }
            }
            process?.Dispose();
            try { File.Delete(resultFile); } catch { }
        }
    }

    private static bool IsSteamRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("steam");
            try
            {
                return procs.Length > 0;
            }
            finally
            {
                foreach (var p in procs)
                    try { p.Dispose(); } catch { }
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>本地获取游戏名（纯离线）：优先 appmanifest_acf，兜底解析 appinfo.vdf（中文名优先）。</summary>
    private string? GetLocalGameName(uint appId)
    {
        try
        {
            var acfPath = _steamPathService.FindAppManifest((int)appId);
            if (acfPath != null)
            {
                var name = ReadAcfName(acfPath);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    LogService.Info(L.Get("LogCat_Extract"), L.Get("Ticket_NameAcf", name));
                    return name;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Extract"), L.Get("Ticket_NameAcfFailed", ex.Message));
        }

        try
        {
            var steamPath = _steamPathService.DetectSteamPath();
            if (string.IsNullOrEmpty(steamPath)) return null;

            var appInfoPath = AppInfoVdf.ResolvePath(steamPath);
            if (appInfoPath == null) return null;

            var names = LoadAppInfoNames(appInfoPath);
            if (names != null && names.TryGetValue(appId, out var name) && !string.IsNullOrWhiteSpace(name))
            {
                LogService.Info(L.Get("LogCat_Extract"), L.Get("Ticket_NameAppInfo", name));
                return name;
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Extract"), L.Get("Ticket_NameAppInfoFailed", ex.Message));
        }
        return null;
    }

    private static string? ReadAcfName(string acfPath)
    {
        foreach (var line in File.ReadAllLines(acfPath))
        {
            var match = AcfNameRegex.Match(line.Trim());
            if (match.Success)
                return match.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        return null;
    }

    // 分片目录的时间戳不随分片内容变化，取最新写入的分片时间
    private static DateTime GetAppInfoLastWriteUtc(string path)
    {
        if (!Directory.Exists(path)) return File.GetLastWriteTimeUtc(path);

        var latest = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(path, "appinfo_*.vdf"))
        {
            var time = File.GetLastWriteTimeUtc(file);
            if (time > latest) latest = time;
        }
        return latest;
    }

    private Dictionary<uint, string>? LoadAppInfoNames(string appInfoPath)
    {
        var lastWrite = GetAppInfoLastWriteUtc(appInfoPath);
        if (_cachedAppInfoNames != null &&
            _cachedAppInfoPath == appInfoPath &&
            _cachedAppInfoTime == lastWrite)
        {
            return _cachedAppInfoNames;
        }

        var entries = AppInfoVdf.Parse(appInfoPath);
        var names = new Dictionary<uint, string>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Name != null)
                names[entry.AppId] = entry.Name;
        }

        _cachedAppInfoPath = appInfoPath;
        _cachedAppInfoTime = lastWrite;
        _cachedAppInfoNames = names;
        return names;
    }

    private static string WriteTicketsFile(uint appId, string? gameName, byte[] appTicket, byte[] eticket)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "cache", "denuvo",
            appId.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);

        var path = Path.Combine(dir, "tickets.txt");
        var now = DateTime.Now;
        var content = new StringBuilder()
            .Append("appid:").Append(appId.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append("appticket(").Append(appTicket.Length).Append("bytes):").Append(Hex(appTicket)).Append('\n')
            .Append("eticket(").Append(eticket.Length).Append("bytes):").Append(Hex(eticket)).Append('\n')
            .Append('\n');
        if (!string.IsNullOrEmpty(gameName))
            content.Append(L.Get("Ticket_FileGameName", gameName)).Append('\n');
        content
            .Append(L.Get("Ticket_FileExtractTime", now.ToString("yyyy-MM-dd HH:mm:ss"))).Append('\n')
            .Append(L.Get("Ticket_FileExpireTime", now.AddMinutes(30).ToString("yyyy-MM-dd HH:mm:ss"))).Append('\n');
        var text = content.ToString();

        var tmp = Path.Combine(dir, $".tickets.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        try { File.Delete(tmp); } catch { }

        LogService.Info(L.Get("LogCat_Extract"), L.Get("Ticket_Saved", path, appTicket.Length, eticket.Length));
        return path;
    }

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
}
