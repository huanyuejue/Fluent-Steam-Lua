using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SteamLuaManager.Services;

namespace SteamLuaManager.Controls;

/// <summary>
/// 异步加载远程图片的 Image：绑定 SourceUrl 后由调用方触发 BeginLoad()（懒加载），
/// 仅内存缓存避免重复请求；下载完成后回 UI 线程设置 Source；失败保持空白。
/// URL 链以 "|" 分隔，支持三种候选：
///   file:// 本地文件（已落盘封面）；storeapi://{appId} 标记触发 Store API 解析真实 URL；
///   其余按普通 HTTP 下载。
/// </summary>
public class AsyncImage : Image
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        // 带浏览器指纹头，避免 CDN 将空 User-Agent 请求判为 bot 而限速/下发挑战页
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        return client;
    }

    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new();
    private static readonly ConcurrentQueue<string> CacheOrder = new();
    private static readonly object CacheLock = new();
    private static readonly SemaphoreSlim Throttle = new(4);
    private const int MaxCacheCount = 600;
    private const int TrimBatchSize = 150;

    private int _sourceVersion;
    private bool _started;

    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl), typeof(string), typeof(AsyncImage), new PropertyMetadata("", OnSourceUrlChanged));

    public string SourceUrl
    {
        get => (string)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
    }

    /// <summary>为 true 时 SourceUrl 变化不立即下载，等待 BeginLoad() 手动触发（视口懒加载场景）。</summary>
    public static readonly DependencyProperty DeferLoadingProperty = DependencyProperty.Register(
        nameof(DeferLoading), typeof(bool), typeof(AsyncImage), new PropertyMetadata(false));

    public bool DeferLoading
    {
        get => (bool)GetValue(DeferLoadingProperty);
        set => SetValue(DeferLoadingProperty, value);
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var image = (AsyncImage)d;
        // 清除旧图并作废上次加载，即使刷新后复用相同的文件路径。
        image._started = false;
        image._sourceVersion++;
        image.Source = null;
        if (image.DeferLoading) return;

        // XAML 按声明顺序应用属性：SourceUrl 可能先于 DeferLoading 设置，
        // 延迟一个调度周期确认属性全部应用后再决定是否立即加载。
        _ = image.Dispatcher.InvokeAsync(() =>
        {
            if (!image.DeferLoading) image.BeginLoad();
        });
    }

    public void BeginLoad()
    {
        if (_started) return;
        _started = true;

        var url = SourceUrl;
        if (string.IsNullOrEmpty(url)) return;

        _ = LoadCoreAsync(url, _sourceVersion);
    }

    private static bool IsLocalFile(string candidate) =>
        candidate.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !candidate.Contains("://");

    private async Task LoadCoreAsync(string url, int version)
    {
        var urls = url.Split('|', StringSplitOptions.RemoveEmptyEntries);
        // 本地封面可能被同名替换，含本地候选的链不能只按 URL 复用旧图。
        var cacheable = !Array.Exists(urls, IsLocalFile);
        if (cacheable && Cache.TryGetValue(url, out var cached))
        {
            Source = cached;
            return;
        }

        BitmapImage? bitmap = null;

        await Throttle.WaitAsync();
        try
        {
            if (_sourceVersion != version) return;
            foreach (var candidate in urls)
            {
                if (IsLocalFile(candidate))
                {
                    bitmap = await Task.Run(() => TryLoadLocalFile(candidate)).ConfigureAwait(false);
                    if (bitmap != null) break;
                    continue;
                }
                if (candidate.StartsWith("storeapi://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    var bytes = await Http.GetByteArrayAsync(candidate.Trim()).ConfigureAwait(false);
                    bitmap = CreateBitmap(bytes);
                    if (bitmap != null) break;
                }
                catch (Exception)
                {
                    // 尝试下一个候选
                }
            }

            if (bitmap == null)
            {
                // 模板 URL 全部失败（新游戏已迁移到带哈希的新 CDN 结构）→ 经 Store API 解析真实 header URL 再试一次
                var fallbackUrl = await TryResolveStoreApiFallback(url);
                if (!string.IsNullOrEmpty(fallbackUrl))
                {
                    try
                    {
                        var bytes = await Http.GetByteArrayAsync(fallbackUrl).ConfigureAwait(false);
                        bitmap = CreateBitmap(bytes);
                    }
                    catch (Exception)
                    {
                        // 兜底失败，保持空白
                    }
                }
            }
        }
        finally
        {
            Throttle.Release();
        }

        if (bitmap == null)
        {
            return;
        }

        void Publish()
        {
            // 同一 URL 也可能已经重新绑定，过期结果不能写入共享缓存。
            if (_sourceVersion != version) return;
            if (cacheable) AddToCache(url, bitmap);
            Source = bitmap;
        }

        if (Dispatcher.CheckAccess()) Publish();
        else await Dispatcher.InvokeAsync(Publish);
    }

    private static void AddToCache(string url, BitmapImage bitmap)
    {
        // 多个 UI 线程可能共享缓存，插入、入队和批量淘汰必须一起执行。
        lock (CacheLock)
        {
            if (!Cache.TryAdd(url, bitmap)) return;
            CacheOrder.Enqueue(url);
            if (Cache.Count <= MaxCacheCount) return;
            for (var i = 0; i < TrimBatchSize && CacheOrder.TryDequeue(out var oldKey); i++)
                Cache.TryRemove(oldKey, out _);
        }
    }

    private static BitmapImage? CreateBitmap(byte[] bytes)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            // 卡片最大 220pt，按 2x 解码足够，显存/CPU 占用降数倍
            bitmap.DecodePixelWidth = 460;
            bitmap.StreamSource = new MemoryStream(bytes);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapImage? TryLoadLocalFile(string candidate)
    {
        try
        {
            var path = new Uri(candidate).LocalPath;
            if (!File.Exists(path)) return null;
            return CreateBitmap(File.ReadAllBytes(path));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>URL 链含 storeapi://{appId} 标记时，经服务实时解析真实封面 URL。</summary>
    private static async Task<string?> TryResolveStoreApiFallback(string url)
    {
        var marker = Array.Find(url.Split('|'), u => u.StartsWith("storeapi://", StringComparison.OrdinalIgnoreCase));
        if (marker == null || !int.TryParse(marker["storeapi://".Length..], out var appId))
        {
            return null;
        }
        if (_storeApi == null)
        {
            _storeApi = SteamLuaManager.App.ServiceProvider?.GetService(typeof(ISteamApiService)) as ISteamApiService;
        }
        if (_storeApi == null) return null;
        return await _storeApi.ResolveHeaderUrlAsync(appId);
    }

    private static ISteamApiService? _storeApi;
}
