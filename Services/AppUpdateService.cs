using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;

namespace SteamLuaManager.Services;

public sealed record StagedAppUpdate(string StagingDir, string TargetDir, string ExeName, string Version, bool IsLoose);

public interface IAppUpdateService
{
    Task<StagedAppUpdate> DownloadAndStageAsync(UpdateCheckResult check, IProgress<string>? status, IProgress<int>? progress, CancellationToken ct = default);
    bool TryStartUpdater(StagedAppUpdate staged);
    void CleanupLeftoverUpdateFiles();
}

public class AppUpdateService : IAppUpdateService
{
    private readonly IHttpClientProvider _httpClientProvider;
    private readonly ISettingsService _settingsService;
    private const string StagingPrefix = ".FluentSteamLua-update-";

    // 单下载源总预算：多源串行，慢源不能无限拖；用户取消走 ct 立刻中断
    private static readonly TimeSpan PerSourceBudget = TimeSpan.FromSeconds(300);

    public AppUpdateService(IHttpClientProvider httpClientProvider, ISettingsService settingsService)
    {
        _httpClientProvider = httpClientProvider;
        _settingsService = settingsService;
    }

    public static string InstallDir => AppDomain.CurrentDomain.BaseDirectory;

    public static string ExeName => Path.GetFileName(Environment.ProcessPath ?? "SteamLuaManager.exe");

    // 散文件版安装目录旁必有主 dll；单文件版（新旧命名）都没有
    private static bool IsLooseInstall() =>
        File.Exists(Path.Combine(InstallDir, "SteamLuaManager.dll"));

    public async Task<StagedAppUpdate> DownloadAndStageAsync(
        UpdateCheckResult check, IProgress<string>? status, IProgress<int>? progress, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var isLoose = IsLooseInstall();
        var exeName = ExeName;
        var url = isLoose ? check.LooseAssetUrl : check.SingleAssetUrl;
        if (string.IsNullOrEmpty(url))
            throw new InvalidOperationException(L.Get("Svc_AusNoAsset"));

        // 安装目录不可写时直接报错，免得下完包才发现装不上
        try
        {
            using var probe = new FileStream(Path.Combine(InstallDir, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            throw new InvalidOperationException(L.Get("Svc_AusDirNotWritable"), ex);
        }

        // 下载源：用户在设置里选了镜像则该镜像首位、直连垫底
        var sources = GitHubMirror.WithAssetMirrors(url, _settingsService.Load().ManifestMirror);
        Exception? lastError = null;
        string? downloadedZip = null;
        for (var i = 0; i < sources.Count; i++)
        {
            var src = sources[i];
            status?.Report(i == 0
                ? L.Get("Svc_AusDownloading", GitHubMirror.SourceDisplayName(src))
                : L.Get("Svc_AusRetrySource", GitHubMirror.SourceDisplayName(sources[i - 1]), GitHubMirror.SourceDisplayName(src)));

            string? tempZip = null;
            try
            {
                using (var response = await _httpClientProvider.SendWithProxyRetryAsync(
                           "app-update",
                           TimeSpan.FromSeconds(120),
                           client => client.GetAsync(src, HttpCompletionOption.ResponseHeadersRead),
                           HttpHeaderHelper.ConfigureApp).WaitAsync(PerSourceBudget, ct))
                {
                    response.EnsureSuccessStatusCode();
                    var totalBytes = response.Content.Headers.ContentLength ?? -1;

                    await using var httpStream = await response.Content.ReadAsStreamAsync(ct);
                    var path = Path.Combine(Path.GetTempPath(), $"FluentSteamLuaUpdate_{Guid.NewGuid():N}.zip");
                    await using var fileStream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    tempZip = path;

                    var buffer = new byte[81920];
                    long readBytes = 0;
                    int bytesRead;
                    while ((bytesRead = await httpStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
                        readBytes += bytesRead;
                        if (totalBytes > 0 && progress != null)
                        {
                            var percent = (int)(readBytes * 100 / totalBytes);
                            progress.Report(Math.Clamp(percent, 0, 100));
                        }
                    }
                }

                downloadedZip = tempZip;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                LogService.Warn(L.Get("LogCat_Update"), L.Get("Svc_AusSourceFailed", src, ex.Message));
            }
            finally
            {
                if (tempZip != null && downloadedZip == null)
                {
                    try { File.Delete(tempZip); } catch { }
                }
            }
        }

        if (downloadedZip == null)
            throw new InvalidOperationException(L.Get("Svc_AusDownloadFailed", sources.Count, lastError?.Message), lastError);

        string? workspace = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            status?.Report(L.Get("Svc_AusExtracting"));

            using (var archive = ZipFile.OpenRead(downloadedZip))
            {
                var hasExe = archive.Entries.Any(e =>
                    string.Equals(Path.GetFileName(e.FullName), exeName, StringComparison.OrdinalIgnoreCase));
                if (!hasExe)
                    throw new InvalidOperationException(L.Get("Svc_AusNoExe"));
            }

            // 每次更新使用独立目录，payload 与更新器、备份互不混用。
            var root = Path.Combine(InstallDir, StagingPrefix + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(root)) throw new IOException(L.Get("Svc_AusBadPath"));
            workspace = Directory.CreateDirectory(root).FullName;
            var stagingDir = Directory.CreateDirectory(Path.Combine(workspace, "payload")).FullName;
            using (var archive = ZipFile.OpenRead(downloadedZip))
            {
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var dest = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                    if (!dest.StartsWith(Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(L.Get("Svc_AusBadPath"));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                    try { File.SetAttributes(dest, FileAttributes.Normal); } catch { }
                }
            }

            status?.Report(L.Get("Svc_AusReady"));
            return new StagedAppUpdate(workspace, InstallDir, exeName, check.LatestVersion.ToString(), isLoose);
        }
        catch
        {
            if (workspace != null) TryCleanup(workspace, requireCompleted: false);
            throw;
        }
        finally
        {
            try { File.Delete(downloadedZip); } catch { }
        }
    }

    public bool TryStartUpdater(StagedAppUpdate staged)
    {
        var updaterDir = Path.Combine(staged.StagingDir, "updater");
        if (Directory.Exists(updaterDir)) return false;
        var started = false;
        try
        {
            // 每次释放全新的 Updater，与主程序版本同步
            Directory.CreateDirectory(updaterDir);

            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("SteamLuaManager.Resources.Updater.zip");
            if (stream == null)
            {
                LogService.Warn(L.Get("LogCat_Update"), L.Get("Svc_AusUpdaterMissing"));
                return false;
            }
            using var zip = new ZipArchive(stream);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var dest = Path.GetFullPath(Path.Combine(updaterDir, entry.FullName));
                if (!dest.StartsWith(Path.GetFullPath(updaterDir) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
                try { File.SetAttributes(dest, FileAttributes.Normal); } catch { }
            }

            var updaterExe = Path.Combine(updaterDir, "Updater.exe");
            if (!File.Exists(updaterExe))
            {
                LogService.Warn(L.Get("LogCat_Update"), L.Get("Svc_AusUpdaterExtractFailed"));
                return false;
            }

            // 逐个传参，由运行时负责转义；手拼命令行会在路径末尾反斜杠处损坏引号配对
            var psi = new ProcessStartInfo
            {
                FileName = updaterExe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add("--staging");
            psi.ArgumentList.Add(staged.StagingDir);
            psi.ArgumentList.Add("--target");
            psi.ArgumentList.Add(staged.TargetDir);
            psi.ArgumentList.Add("--exe");
            psi.ArgumentList.Add(staged.ExeName);
            psi.ArgumentList.Add("--version");
            psi.ArgumentList.Add(staged.Version);
            using var process = Process.Start(psi);
            if (process == null) return false;
            started = true;
            LogService.Info(L.Get("LogCat_Update"), L.Get("Svc_AusUpdaterStarted", staged.Version));
            return true;
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Update"), L.Get("Svc_AusUpdaterStartFailed", ex.Message));
            return false;
        }
        finally
        {
            if (!started) TryCleanup(staged.StagingDir, requireCompleted: false);
        }
    }

    public void CleanupLeftoverUpdateFiles()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(InstallDir, StagingPrefix + "*"))
                TryCleanup(dir, requireCompleted: true);
        }
        catch { }
    }

    private static void TryCleanup(string dir, bool requireCompleted)
    {
        try
        {
            var name = Path.GetFileName(dir);
            var parent = Path.GetDirectoryName(dir);
            if (!string.Equals(parent, Path.TrimEndingDirectorySeparator(InstallDir), StringComparison.OrdinalIgnoreCase)
                || !name.StartsWith(StagingPrefix, StringComparison.Ordinal)
                || name.Length != StagingPrefix.Length + 32
                || !Guid.TryParseExact(name[StagingPrefix.Length..], "N", out _)
                || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;

            // 启动时只清理更新器确认成功的本轮目录，保留活动或回滚失败的备份。
            var marker = Path.Combine(dir, ".completed");
            if (requireCompleted && (!File.Exists(marker) || File.ReadAllText(marker) != name)) return;
            if (!requireCompleted && Directory.Exists(Path.Combine(dir, "backup"))) return;
            foreach (var part in new[] { "payload", "updater", "backup" })
            {
                var child = Path.Combine(dir, part);
                if (!Directory.Exists(child)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) return;
                Directory.Delete(child, recursive: true);
            }
            // 更新器尚未退出时保留标记，留待下次启动重试。
            if (requireCompleted) File.Delete(marker);
            Directory.Delete(dir);
        }
        catch { }
    }
}
