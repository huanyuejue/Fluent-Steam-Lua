using System.IO;

namespace SteamLuaManager.Services;

// 恢复纯净 Steam 时的一项清理明细：相对 Steam 根目录的路径 + 占用大小/文件数
public sealed record SteamResetItem(string RelativePath, long Bytes, int FileCount);

// 清理计划：BuildPlan 只读枚举，把要删的顶层项和大小先给确认框用
public sealed record SteamResetPlan(string SteamPath, IReadOnlyList<SteamResetItem> Items)
{
    public int Count => Items.Count;

    public long TotalBytes => Items.Sum(i => i.Bytes);

    public int TotalFiles => Items.Sum(i => i.FileCount);
}

// 执行结果：实际删掉的文件数与释放空间，以及删不掉的项（被占用等）
public sealed record SteamResetResult(int RemovedCount, long FreedBytes, IReadOnlyList<string> Failed);

public interface ISteamResetService
{
    SteamResetPlan BuildPlan();
    Task<SteamResetResult> ExecuteAsync(SteamResetPlan plan);
}

// 「净化环境」：把 Steam 恢复成刚安装时的样子。
// 只保留用户自己的东西（steamapps、userdata、登录信息），其余全部删掉；
// 客户端文件由 Steam 下次启动时按缺失校验自己重新下载（logs/bootstrap_log.txt 里能看到 BVerifyInstalledFiles 之后就开始下载）
public sealed class SteamResetService : ISteamResetService
{
    private readonly ISteamPathService _steamPathService;

    // 顶层永远保留的目录：游戏与存档
    private static readonly HashSet<string> KeepTopDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "steamapps", "userdata"
    };

    // config 下只留登录信息：账号列表（含自动登录）与登录设置/账号映射
    private static readonly HashSet<string> KeepConfigFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "loginusers.vdf", "config.vdf"
    };

    // Steam Guard 的本机令牌文件以 ssfn 开头，删了下次登录要重新验证
    private const string SteamGuardPrefix = "ssfn";
    private const string SteamExeName = "steam.exe";

    public SteamResetService(ISteamPathService steamPathService) => _steamPathService = steamPathService;

    public SteamResetPlan BuildPlan()
    {
        var steamPath = _steamPathService.GetCustomPath() ?? _steamPathService.DetectSteamPath();
        if (string.IsNullOrEmpty(steamPath) || !Directory.Exists(steamPath))
            throw new InvalidOperationException(L.Get("Svc_CantDetectSteamPath"));
        // 盘符根目录绝不能当成 Steam 目录来清，宁可报错让用户检查路径
        if (string.Equals(Path.GetFullPath(steamPath).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetPathRoot(Path.GetFullPath(steamPath))?.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.Get("Svc_CantDetectSteamPath"));
        if (!File.Exists(Path.Combine(steamPath, SteamExeName)))
            throw new InvalidOperationException(L.Get("Reset_NoSteamExe"));

        var items = new List<SteamResetItem>();
        foreach (var entry in new DirectoryInfo(steamPath).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo)
            {
                if (KeepTopDirectories.Contains(entry.Name)) continue;
                if (entry.Name.Equals("config", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(entry.FullName))
                    {
                        var name = Path.GetFileName(child);
                        if (File.Exists(child) && KeepConfigFiles.Contains(name)) continue;
                        AddItem(items, child, Path.Combine("config", name));
                    }
                    continue;
                }
            }
            else
            {
                if (entry.Name.Equals(SteamExeName, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.Name.StartsWith(SteamGuardPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            }

            AddItem(items, entry.FullName, entry.Name);
        }

        return new SteamResetPlan(steamPath, items);
    }

    public Task<SteamResetResult> ExecuteAsync(SteamResetPlan plan)
    {
        var root = Path.GetFullPath(plan.SteamPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var removed = 0;
        long freed = 0;
        var failed = new List<string>();

        foreach (var item in plan.Items)
        {
            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(root, item.RelativePath));
            }
            catch
            {
                failed.Add(item.RelativePath);
                continue;
            }

            // 防御式再校一遍：就算 plan 被改过，也不允许删到保留项或根目录外面
            if (IsProtected(root, full)) continue;
            if (!Directory.Exists(full) && !File.Exists(full)) continue;

            if (Directory.Exists(full))
                DeleteTree(full, root, failed, ref removed, ref freed);
            else
                DeleteFile(full, root, failed, ref removed, ref freed);
        }

        LogService.Info(L.Get("LogCat_Kernel"), L.Get("Reset_LogDone", removed, FormatSize(freed)));
        return Task.FromResult(new SteamResetResult(removed, freed, failed));
    }

    public static string FormatSize(long bytes) => (bytes / 1048576.0).ToString("F1");

    private static void AddItem(List<SteamResetItem> items, string fullPath, string relativePath)
    {
        var (bytes, files) = Measure(fullPath);
        items.Add(new SteamResetItem(relativePath, bytes, files));
    }

    // 只统计大小；遇到重解析点（junction/符号链接）不跟进去，免得把别的盘算进来
    private static (long Bytes, int Files) Measure(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return (0, 0);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                long bytes = 0;
                var files = 0;
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                {
                    var (b, f) = Measure(child);
                    bytes += b;
                    files += f;
                }
                return (bytes, files);
            }
            return (new FileInfo(path).Length, 1);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static bool IsProtected(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        if (relative.Length == 0 || relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return true;
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var first = parts[0];
        if (KeepTopDirectories.Contains(first)) return true;
        if (first.Equals(SteamExeName, StringComparison.OrdinalIgnoreCase)) return true;
        if (first.StartsWith(SteamGuardPrefix, StringComparison.OrdinalIgnoreCase)) return true;
        if (first.Equals("config", StringComparison.OrdinalIgnoreCase))
        {
            // config 目录本身不能整删；只留登录用的两个文件
            if (parts.Length == 1) return true;
            if (parts.Length == 2 && KeepConfigFiles.Contains(parts[1])) return true;
        }
        return false;
    }

    private static void DeleteTree(string dir, string root, List<string> failed, ref int removed, ref long freed)
    {
        string[] children;
        try
        {
            children = Directory.GetFileSystemEntries(dir);
        }
        catch (Exception ex)
        {
            failed.Add(Path.GetRelativePath(root, dir));
            LogService.Warn(L.Get("LogCat_Kernel"), L.Get("Reset_LogDeleteFailed", Path.GetRelativePath(root, dir), ex.Message));
            return;
        }

        foreach (var child in children)
        {
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(child);
            }
            catch (Exception ex)
            {
                failed.Add(Path.GetRelativePath(root, child));
                LogService.Warn(L.Get("LogCat_Kernel"), L.Get("Reset_LogDeleteFailed", Path.GetRelativePath(root, child), ex.Message));
                continue;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                // 链接本身可以删，但不进入它指向的目录（可能指向用户数据）
                try
                {
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        Directory.Delete(child, false);
                    }
                    else
                    {
                        File.SetAttributes(child, FileAttributes.Normal);
                        File.Delete(child);
                    }
                    removed++;
                }
                catch (Exception ex)
                {
                    failed.Add(Path.GetRelativePath(root, child));
                    LogService.Warn(L.Get("LogCat_Kernel"), L.Get("Reset_LogDeleteFailed", Path.GetRelativePath(root, child), ex.Message));
                }
                continue;
            }

            if ((attrs & FileAttributes.Directory) != 0)
                DeleteTree(child, root, failed, ref removed, ref freed);
            else
                DeleteFile(child, root, failed, ref removed, ref freed);
        }

        try
        {
            Directory.Delete(dir, false);
        }
        catch (Exception ex)
        {
            failed.Add(Path.GetRelativePath(root, dir));
            LogService.Warn(L.Get("LogCat_Kernel"), L.Get("Reset_LogDeleteFailed", Path.GetRelativePath(root, dir), ex.Message));
        }
    }

    private static void DeleteFile(string path, string root, List<string> failed, ref int removed, ref long freed)
    {
        try
        {
            var info = new FileInfo(path);
            var length = info.Length;
            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                info.Attributes &= ~FileAttributes.ReadOnly;
            info.Delete();
            removed++;
            freed += length;
        }
        catch (Exception ex)
        {
            failed.Add(Path.GetRelativePath(root, path));
            LogService.Warn(L.Get("LogCat_Kernel"), L.Get("Reset_LogDeleteFailed", Path.GetRelativePath(root, path), ex.Message));
        }
    }
}
