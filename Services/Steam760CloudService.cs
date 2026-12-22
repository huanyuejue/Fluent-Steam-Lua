using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SteamLuaManager.Services;

/// <summary>Steam Cloud 760 里的一个文件（逻辑路径为 <accountId>/<appId>/<文件名>）。</summary>
public sealed record Steam760File(string Path, string AccountId, string AppId, string Name, long Size, DateTime? ModifiedTime);

public sealed record Steam760Inventory(string Identity, IReadOnlyList<Steam760File> Files);

// App 760 的云存储配额（含 Steam 截图等全部 760 数据）。
public sealed record Steam760Quota(long UsedBytes, long MaxBytes, long UsedFiles, long MaxFiles);

public interface ISteam760CloudService
{
    // 每次都会另起一个子进程调用 CloudRedirect 的 CLI，不在界面进程加载 hook DLL
    Task<Steam760Inventory> ListAsync(CancellationToken ct = default);
    Task DeleteAsync(string path, CancellationToken ct = default);
    // 按逻辑路径把一个文件读回本地，用于删除前的备份
    Task ReadAsync(string path, string destinationPath, CancellationToken ct = default);
    Task<CloudProviderStore.CloudProbeResult> ProbeAsync(CancellationToken ct = default);
    Task DeleteManyAsync(IReadOnlyList<string> paths, IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default);
    Task<Steam760Quota> GetQuotaAsync(CancellationToken ct = default);
}

/// <summary>
/// Steam Cloud 760 管理：通过 cloud_redirect.dll 导出的 provider-files 命令读列表、删除文件。
/// 子进程仍由本程序的 --cloud760-worker 模式承担，界面进程不加载 hook DLL。
/// </summary>
public sealed class Steam760CloudService : ISteam760CloudService
{
    private readonly ISteamPathService _steamPathService;

    public Steam760CloudService(ISteamPathService steamPathService) => _steamPathService = steamPathService;

    private string? ResolveSteamPath()
    {
        var custom = _steamPathService.GetCustomPath();
        return string.IsNullOrWhiteSpace(custom) ? _steamPathService.DetectSteamPath() : custom;
    }

    private string ResolveLibraryPath(string steamPath)
    {
        var configured = _steamPathService.GetCloudLibraryPath();
        if (string.IsNullOrWhiteSpace(configured)) return Path.Combine(steamPath, "cloud_redirect.dll");
        return Path.IsPathRooted(configured) ? configured : Path.Combine(steamPath, configured);
    }

    public async Task<Steam760Inventory> ListAsync(CancellationToken ct = default)
    {
        using var doc = await RunAsync("list", "", ct);
        var root = doc.RootElement;
        if (!Success(root)) throw new InvalidOperationException(ErrorText(root));

        var identity = root.TryGetProperty("identity", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() ?? "" : "";
        var files = new List<Steam760File>();
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in entries.EnumerateArray())
            {
                var path = e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString() ?? "" : "";
                if (path.Length == 0) continue;
                var parts = path.Split('/', 3);
                var account = parts.Length > 0 ? parts[0] : "";
                var app = parts.Length > 1 ? parts[1] : "";
                var name = parts.Length > 2 ? parts[2] : path;
                var size = GetLong(e, "size");
                DateTime? modified = null;
                var stamp = GetLong(e, "modified_time");
                if (stamp > 0 && stamp <= 253402300799L) modified = DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime;
                files.Add(new Steam760File(path, account, app, name, size, modified));
            }
        }
        return new Steam760Inventory(identity, files);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        using var doc = await RunAsync("delete", path, ct);
        var root = doc.RootElement;
        if (!Success(root)) throw new InvalidOperationException(ErrorText(root));
    }

    // 删除是独立的 Steam 请求，多个文件并发发，限制同时在跑的 worker 数量。
    // 每删完一个回报一次进度；失败项收集完再一起抛出，不放弃其它已发出的删除。
    public async Task DeleteManyAsync(IReadOnlyList<string> paths, IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (paths.Count == 0) return;
        using var gate = new SemaphoreSlim(4, 4);
        var failures = new List<Exception>();
        var done = 0;
        async Task One(string path)
        {
            await gate.WaitAsync(ct);
            try
            {
                await DeleteAsync(path, ct);
                progress?.Report((Interlocked.Increment(ref done), paths.Count));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (failures) failures.Add(new InvalidOperationException($"{path}: {ex.Message}", ex));
            }
            finally
            {
                gate.Release();
            }
        }
        await Task.WhenAll(paths.Select(One));
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("；",
                failures.Select(f => f.Message).Distinct()));
    }

    public async Task ReadAsync(string path, string destinationPath, CancellationToken ct = default)
    {
        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        using var doc = await RunAsync("read", path, ct, destinationPath);
        var root = doc.RootElement;
        if (!Success(root)) throw new InvalidOperationException(ErrorText(root));
    }

    // 连接测试复用同一份 list 结果，只报告账/应用数量与样例路径。
    public async Task<CloudProviderStore.CloudProbeResult> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            var inv = await ListAsync(ct);
            var accounts = inv.Files.Select(f => f.AccountId).Where(s => s.Length > 0).Distinct().Count();
            // 账号目录是虚拟的：没有文件时列表不返回 account 行，但 identity 已经能确认账号存在
            if (accounts == 0 && !string.IsNullOrEmpty(inv.Identity)) accounts = 1;
            var apps = inv.Files.Select(f => f.AppId).Where(s => s.Length > 0).Distinct().Count();
            return new CloudProviderStore.CloudProbeResult(accounts, apps, inv.Files.FirstOrDefault()?.Path, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CloudProviderStore.CloudProbeResult(0, 0, null, FriendlySteam760Error(ex.Message));
        }
    }

    // 读取 Steam AppID 760 的总云存储配额（包含游戏文件、截图等所有 760 数据）。
    public async Task<Steam760Quota> GetQuotaAsync(CancellationToken ct = default)
    {
        var (steamPath, library) = ResolveRuntimePaths();
        var dir = Path.Combine(Path.GetTempPath(), "SteamLuaManager", "steam760");
        Directory.CreateDirectory(dir);
        var token = Guid.NewGuid().ToString("N");
        var initPath = Path.Combine(dir, token + ".init.json");
        try
        {
            var init = new JsonObject { ["steam_path"] = steamPath };
            File.WriteAllText(initPath, init.ToJsonString(), new UTF8Encoding(false));
            var psi = CreateWorkerStartInfo(library, "provider-quota", "steam760", initPath);
            var (stdout, stderr) = await RunWorkerProcessAsync(psi, ct);
            using var doc = ParseResult(stdout);
            if (doc == null)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                    ? L.Get("Cloud_Steam760_NoResult")
                    : L.Get("Cloud_Steam760_BadResult", stderr.Trim()));
            var root = doc.RootElement;
            if (!Success(root)) throw new InvalidOperationException(ErrorText(root));
            return new Steam760Quota(
                GetLong(root, "used_bytes"), GetLong(root, "max_bytes"),
                GetLong(root, "used_files"), GetLong(root, "max_files"));
        }
        finally
        {
            try { File.Delete(initPath); } catch { }
        }
    }

    private (string SteamPath, string Library) ResolveRuntimePaths()
    {
        var steamPath = ResolveSteamPath();
        if (string.IsNullOrWhiteSpace(steamPath))
            throw new InvalidOperationException(L.Get("Cloud_Steam760_NoSteam"));
        var library = ResolveLibraryPath(steamPath);
        if (!File.Exists(library))
            throw new InvalidOperationException(L.Get("Cloud_Steam760_NoDll"));
        return (steamPath, library);
    }

    private static ProcessStartInfo CreateWorkerStartInfo(string library, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? "SteamLuaManager.exe",
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("--cloud760-worker");
        psi.ArgumentList.Add(library);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }

    private static async Task<(string Stdout, string Stderr)> RunWorkerProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        using var process = Process.Start(psi) ?? throw new InvalidOperationException(L.Get("Cloud_Steam760_WorkerFailed"));
        // Read with no token: once the process has exited its pipes are about to close,
        // and racing a cancellation against that would hide the real timeout classification.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
            if (!ct.IsCancellationRequested)
                throw new InvalidOperationException(L.Get("Cloud_Steam760_Timeout"));
            throw;
        }
        return (await stdoutTask, await stderrTask);
    }

    private static JsonDocument? ParseResult(string stdout)
    {
        for (var i = stdout.IndexOf('{'); i >= 0; i = stdout.IndexOf('{', i + 1))
        {
            try
            {
                return JsonDocument.Parse(stdout.AsMemory(i));
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static bool Success(JsonElement root) =>
        root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;

    private static string ErrorText(JsonElement root)
    {
        if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
        {
            var msg = e.GetString();
            if (!string.IsNullOrWhiteSpace(msg)) return FriendlySteam760Error(msg);
        }
        return root.TryGetProperty("errors", out var errors) ? errors.ToString() : "Provider rejected the request";
    }

    // CR 的 native client 用固定错误标识说明连接处失败；Steam 不在运行时不要只抛
    // steam_pipe_unavailable 这样的内部名字，直接告诉用户先启动/登录 Steam。
    private static string FriendlySteam760Error(string message)
    {
        if (message.Contains("steam_pipe_unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steamclient_load_failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steamclient_factory_unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steam_client_interface_unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steam_user_unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steam_remote_storage_unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steam_unified_messages_unavailable", StringComparison.OrdinalIgnoreCase))
            return L.Get("Cloud_Steam760_SteamNotRunning");
        if (message.Contains("steam_user_not_logged_in", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("steam_account_id_unavailable", StringComparison.OrdinalIgnoreCase))
            return L.Get("Cloud_Steam760_SteamNotLoggedIn");
        if (message.Contains("cloud_disabled", StringComparison.OrdinalIgnoreCase))
            return L.Get("Cloud_Steam760_SteamCloudDisabled");
        return message;
    }

    // 结果里的数字有的版本是 JSON 数字，有的是数字字符串，两种都接。
    private static long GetLong(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }

    private async Task<JsonDocument> RunAsync(string operation, string path, CancellationToken ct,
        string? payloadPath = null)
    {
        var (steamPath, library) = ResolveRuntimePaths();

        var dir = Path.Combine(Path.GetTempPath(), "SteamLuaManager", "steam760");
        Directory.CreateDirectory(dir);
        var token = Guid.NewGuid().ToString("N");
        var initPath = Path.Combine(dir, token + ".init.json");
        var requestPath = Path.Combine(dir, token + ".request.json");
        try
        {
            var init = new JsonObject { ["steam_path"] = steamPath };
            File.WriteAllText(initPath, init.ToJsonString(), new UTF8Encoding(false));
            var request = new JsonObject { ["operation"] = operation, ["path"] = path };
            if (!string.IsNullOrEmpty(payloadPath)) request["payload_path"] = payloadPath;
            File.WriteAllText(requestPath, request.ToJsonString(), new UTF8Encoding(false));

            var psi = CreateWorkerStartInfo(library, "provider-files", "steam760", initPath, requestPath);
            var (stdout, stderr) = await RunWorkerProcessAsync(psi, ct);

            // CLI 的 stdout 可能夹着诊断文字；结果对象的 entries 里还有多个对象，
            // 不能按首尾大括号截取（那样会从最后一个 entry 开始，解析到 "]" 就报错）。
            // 从各个 '{' 起尝试解析到末尾，第一个能完整消化的就是结果对象。
            var doc = ParseResult(stdout);
            if (doc != null) return doc;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr)
                ? L.Get("Cloud_Steam760_NoResult")
                : L.Get("Cloud_Steam760_BadResult", stderr.Trim()));
        }
        finally
        {
            try { File.Delete(requestPath); } catch { }
            try { File.Delete(initPath); } catch { }
        }
    }
}