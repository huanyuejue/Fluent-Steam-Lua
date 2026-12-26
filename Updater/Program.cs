using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SteamLuaManager;
using SteamLuaManager.Services;

// 独立更新器：主程序退出后接管文件替换，避免运行时文件锁定。
// 参数: --pid <主进程id> --staging <本轮更新目录> --target <安装目录> --exe <主程序文件名> --version <新版本号>
// 仅搬入本轮更新目录下 payload 中的文件，其余文件（配置/缓存/日志）原样保留。
// 成功静默退出（新程序已拉起）；失败弹框说明并尝试回滚，未做任何更改时静默退出。

var opts = ParseArgs(args);
// The updater is a separate process; recover the app's saved language before any dialog.
var language = LocalizationService.GetSystemLanguage();
try
{
    if (opts.TryGetValue("--target", out var settingsDir))
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(settingsDir, "settings.json")));
        if (settings.RootElement.TryGetProperty("Language", out var savedLanguage)
            && savedLanguage.ValueKind == JsonValueKind.String
            && LocalizationService.IsSupported(savedLanguage.GetString()))
            language = LocalizationService.Normalize(savedLanguage.GetString());
    }
}
catch { } // Missing or unreadable settings use the Windows display language.
LocalizationService.Instance.SetLanguage(language);
if (!opts.TryGetValue("--pid", out var pidText) || !int.TryParse(pidText, out var pid)
    || !opts.TryGetValue("--staging", out var workspace)
    || !opts.TryGetValue("--target", out var targetDir)
    || !opts.TryGetValue("--exe", out var exeName)
    || !opts.TryGetValue("--version", out var version))
{
    Fail(L.Get("Updater_InvalidArgs"));
    return 1;
}

// 日志封顶，避免无限增长
try
{
    var logFile = new FileInfo(Path.Combine(Path.GetTempPath(), "FluentSteamLuaUpdater.log"));
    if (logFile.Exists && logFile.Length > 512 * 1024)
        logFile.Delete();
}
catch { }

Log(L.Get("Updater_Started", pid, workspace, targetDir, exeName, version));
Log(L.Get("Updater_CommandLine", Environment.CommandLine));

// 0. 先试写目标目录：Program Files 一类无权限目录、被管理员属主锁定的目录，
// 在这里就能发现，不用等 30 秒、不走到一半再回滚
if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir) && !CanWriteDirectory(targetDir))
{
    Log(L.Get("Updater_NotWritable"));
    const uint MB_YESNO = 0x04;
    const uint MB_ICONWARNING = 0x30;
    const int IDYES = 6;
    var answer = Native.MessageBoxW(nint.Zero,
        L.Get("Updater_ElevationPrompt", targetDir),
        L.Get("Updater_Title"), MB_YESNO | MB_ICONWARNING);
    if (answer != IDYES)
        return Fail(L.Get("Updater_PermissionCancelled"));
    if (RelaunchElevated(opts))
    {
        Log(L.Get("Updater_Elevated"));
        return 0;
    }
    return Fail(L.Get("Updater_ElevationFailed"));
}

// 1. 等待主进程退出，超时则放弃（不动任何文件）
try
{
    var proc = Process.GetProcessById(pid);
    if (!proc.WaitForExit(30000))
    {
        Log(L.Get("Updater_ExitTimeout"));
        return 0;
    }
}
catch (ArgumentException)
{
    // 进程已不存在，视为已退出
}
catch (Exception ex)
{
    Log(L.Get("Updater_WaitFailedLog", ex.Message));
    return Fail(L.Get("Updater_WaitFailed"));
}

var stagingDir = Path.Combine(workspace, "payload");
if (string.IsNullOrEmpty(workspace) || !Directory.Exists(stagingDir))
    return Fail(L.Get("Updater_StagingMissing"));
if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir))
    return Fail(L.Get("Updater_TargetMissing"));

// 2. 收集待搬入文件（相对路径），校验主程序在其中
// 兼容带顶层目录的老包体布局：根下仅有一个子目录时下沉一层
var rootEntries = Directory.GetFileSystemEntries(stagingDir);
if (rootEntries.Length == 1 && Directory.Exists(rootEntries[0]))
    stagingDir = rootEntries[0];
var stagedFiles = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories)
    .Select(f => Path.GetRelativePath(stagingDir, f))
    .ToList();
if (string.IsNullOrEmpty(exeName)
    || !stagedFiles.Any(f => string.Equals(Path.GetFileName(f), exeName, StringComparison.OrdinalIgnoreCase)))
    return Fail(L.Get("Updater_ExeMissing"));

// 3. 先备份目标同名文件，再搬入；失败按已搬入清单逆序回滚
var backupDir = Path.Combine(workspace, "backup");
var backups = new Dictionary<string, (FileSnapshot Original, FileSnapshot Backup)>();
var moved = new List<(string Rel, FileSnapshot Installed)>();
List<string> stoppedMonitors = new();
try
{
    // 不复用上次失败时可能仍需恢复的备份。
    if (Directory.Exists(backupDir))
        throw new IOException(L.Get("Updater_BackupFailed", backupDir, L.Get("Updater_InvalidArgs")));

    foreach (var rel in stagedFiles)
    {
        var dest = Path.Combine(targetDir, rel);
        if (!File.Exists(dest)) continue;
        var backup = Path.Combine(backupDir, rel);
        Exception? backupError = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                try { File.SetAttributes(dest, FileAttributes.Normal); }
                catch (Exception attrEx) { Log(L.Get("Updater_AttributesFailed", rel, attrEx.Message)); }
                var original = FileSnapshot.Read(dest);
                File.Copy(dest, backup, overwrite: false);
                // 记录副本自身的 ID，替换前再用原件的摘要核对副本。
                backups.Add(rel, (original, FileSnapshot.Read(backup, expectedHash: original.Hash)));
                backupError = null;
                break;
            }
            catch (Exception ex)
            {
                backupError = ex;
                Log(L.Get("Updater_BackupRetry", rel, attempt + 1, ex.Message));
                Thread.Sleep(500);
            }
        }
        if (backupError != null)
            throw new IOException(L.Get("Updater_BackupFailed", rel, backupError.Message), backupError);
    }

    // 搬入前结束正在运行的自家常驻进程（如 SvcMonitor）：只杀路径在目标目录下的同名进程，
    // 主进程前面已经等过退出了；杀完记下来，搬完（无论成败）负责拉起，不把服务搞丢
    stoppedMonitors = StopBlockingProcesses(stagedFiles, targetDir, pid);

    foreach (var rel in stagedFiles)
    {
        var src = Path.Combine(stagingDir, rel);
        var dest = Path.Combine(targetDir, rel);
        var replacing = backups.TryGetValue(rel, out var saved);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        Exception? lastError = null;
        // 杀毒软件/OneDrive 会瞬时锁文件，单次失败直接判死刑太冤，重试几次
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var installed = FileSnapshot.Read(src);
                if (replacing)
                {
                    saved.Backup.Verify(Path.Combine(backupDir, rel));
                    saved.Original.Verify(dest);
                    try { File.SetAttributes(dest, FileAttributes.Normal); } catch { }
                }
                // 未备份的位置只允许首次创建，若途中出现同名文件，保持原样并中止。
                File.Move(src, dest, overwrite: replacing);
                moved.Add((rel, installed));
                lastError = null;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Log(L.Get("Updater_MoveRetry", rel, attempt + 1, ex.Message));
                Thread.Sleep(500);
            }
        }
        if (lastError != null)
            throw new IOException(L.Get("Updater_MoveFailed", rel, lastError.Message), lastError);
    }
    RestartStoppedProcesses(stoppedMonitors);
}
catch (Exception ex)
{
    Log(L.Get("Updater_RollbackStart", ex.Message, moved.Count));
    foreach (var (rel, installed) in moved.AsEnumerable().Reverse())
    {
        try
        {
            var backup = Path.Combine(backupDir, rel);
            var dest = Path.Combine(targetDir, rel);
            if (!backups.TryGetValue(rel, out var saved))
            {
                // 仅撤回本轮成功新增且未被替换或改写的文件，绝不覆盖重新占用的暂存位置。
                installed.Verify(dest);
                File.Move(dest, Path.Combine(stagingDir, rel), overwrite: false);
            }
            else if (!File.Exists(backup))
            {
                Log(L.Get("Updater_RollbackSkipped", rel));
                continue;
            }
            else
            {
                saved.Backup.Verify(backup);
                installed.Verify(dest);
                File.Move(backup, dest, overwrite: true);
            }
            Log(L.Get("Updater_RollbackDone", rel));
        }
        catch (Exception rex)
        {
            Log(L.Get("Updater_RollbackFailed", rel, rex.Message));
        }
    }
    RestartStoppedProcesses(stoppedMonitors);
    return Fail(L.Get("Updater_ReplaceFailed", ex.Message));
}

// 4. 拉起新版（目标 exe 缺失则仅记录，不视为失败，文件已经就位）
var newExePath = Path.Combine(targetDir, exeName);
if (File.Exists(newExePath))
{
    try
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = newExePath,
            WorkingDirectory = targetDir,
            UseShellExecute = true,
        });
        // 只有成功启动新版后才允许清理本轮工作目录和备份。
        if (process != null)
        {
            try { File.WriteAllText(Path.Combine(workspace, ".completed"), Path.GetFileName(workspace)); }
            catch (Exception ex) { Log(L.Get("Updater_StagingCleanupFailed", ex.Message)); }
        }
    }
    catch (Exception ex)
    {
        Log(L.Get("Updater_LaunchFailedLog", ex.Message));
        return Fail(L.Get("Updater_LaunchFailed", ex.Message));
    }
}
else
{
    Log(L.Get("Updater_LaunchSkipped", newExePath));
}

Log(L.Get("Updater_Completed"));
return 0;

// 建删一个临时文件试写，任何异常都算不可写
static bool CanWriteDirectory(string dir)
{
    try
    {
        using var probe = new FileStream(Path.Combine(dir, Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        return true;
    }
    catch
    {
        return false;
    }
}

// 原参数原样透传，拉起提权副本接管；拉起成功后调用方直接退出即可
static bool RelaunchElevated(Dictionary<string, string> opts)
{
    try
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            Verb = "runas",
        };
        foreach (var key in new[] { "--pid", "--staging", "--target", "--exe", "--version" })
        {
            psi.ArgumentList.Add(key);
            psi.ArgumentList.Add(opts[key]);
        }
        Process.Start(psi);
        return true;
    }
    catch (Exception ex)
    {
        Log(L.Get("Updater_ElevationFailedLog", ex.Message));
        return false;
    }
}

// 找出更新包里、当前正从安装目录运行的自家 exe（如常驻的 SvcMonitor），结束并返回待重启路径；
// 路径不在目标目录下的同名进程一律不碰，等过退出的主进程也排除在外
static List<string> StopBlockingProcesses(List<string> stagedFiles, string targetDir, int mainPid)
{
    var stopped = new List<string>();
    var targetFull = Path.GetFullPath(targetDir);
    var exeNames = stagedFiles
        .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        .Select(Path.GetFileName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
    foreach (var exeName in exeNames)
    {
        if (string.IsNullOrEmpty(exeName)) continue;
        Process[] procs;
        try { procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exeName)); }
        catch { continue; }
        foreach (var p in procs)
        {
            try
            {
                if (p.Id == mainPid || p.HasExited) continue;
                var path = p.MainModule?.FileName;
                if (string.IsNullOrEmpty(path)) continue;
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(targetFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                Log(L.Get("Updater_StopProcess", full, p.Id));
                p.Kill();
                if (!p.WaitForExit(5000))
                    Log(L.Get("Updater_StopTimeout", full, p.Id));
                if (!stopped.Contains(full, StringComparer.OrdinalIgnoreCase))
                    stopped.Add(full);
            }
            catch (Exception ex)
            {
                Log(L.Get("Updater_StopFailed", ex.Message));
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }
    }
    return stopped;
}

static void RestartStoppedProcesses(List<string> exePaths)
{
    foreach (var exePath in exePaths)
    {
        try
        {
            if (!File.Exists(exePath)) continue;
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            Log(L.Get("Updater_RestartDone", exePath));
        }
        catch (Exception ex)
        {
            Log(L.Get("Updater_RestartFailed", exePath, ex.Message));
        }
    }
}

static Dictionary<string, string> ParseArgs(string[] raw)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i + 1 < raw.Length; i += 2)
    {
        if (raw[i].StartsWith("--"))
            map[raw[i]] = raw[i + 1];
    }
    return map;
}

static void Log(string message)
{
    try
    {
        File.AppendAllText(
            Path.Combine(Path.GetTempPath(), "FluentSteamLuaUpdater.log"),
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
    }
    catch { }
}

static int Fail(string message)
{
    Log("FAIL: " + message);
    Native.MessageBoxW(nint.Zero, message + L.Get("Updater_ManualDownload"), L.Get("Updater_Title"), 0x10);
    return 1;
}

// 暂存目录与安装目录同卷。移动后文件 ID 不变，摘要额外识别原地改写。
readonly record struct FileSnapshot(ulong Volume, Guid Id, string Hash)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public Guid Id;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdInfo info, int size);

    public static FileSnapshot Read(string path, string? expectedHash = null)
    {
        const int FileIdInfoClass = 18;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Unexpected link: {path}");
        using var file = File.OpenRead(path);
        if (!GetFileInformationByHandleEx(file.SafeFileHandle, FileIdInfoClass, out var info, Marshal.SizeOf<FileIdInfo>()))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (info.Id == Guid.Empty)
            throw new IOException($"Missing file ID: {path}");
        return new FileSnapshot(info.Volume, info.Id, expectedHash ?? Convert.ToHexString(SHA256.HashData(file)));
    }

    public void Verify(string path)
    {
        if (Read(path) != this)
            throw new IOException($"File changed: {path}");
    }
}

static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
