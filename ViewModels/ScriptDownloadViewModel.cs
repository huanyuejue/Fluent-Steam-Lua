using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamLuaManager.Models;
using SteamLuaManager.Services;

namespace SteamLuaManager.ViewModels;

// 远程清单仓库里没有这个游戏的包：与网络故障区分开，不重试也不提示检查网络。
// 只覆盖仓库侧表达"对象不存在"的那几个状态码，其余仍走普通失败重试
internal sealed class RemotePackageMissingException(string message) : Exception(message)
{
    // 各节点给的状态码不统一：S3 直连多是 404，经 Cloudflare 代理常变成 502/503，
    // 部分节点返回 403。是否属于本异常统一由这里判定
    public static bool IsMissingStatus(int statusCode) =>
        statusCode is 403 or 404 or 502 or 503 or 504;

    public static RemotePackageMissingException FromStatusCode(int statusCode) =>
        new(L.Get("Ruku_PackageMissingDetail", statusCode));
}

public partial class ScriptDownloadViewModel : ObservableObject, IDisposable
{
    private readonly ISteamPathService _steamPathService;
    private readonly ISteamDepotService _depotService;
    private readonly ISettingsService _settingsService;
    private readonly IHttpClientProvider _httpClientProvider;
    private readonly ISteamApiService _steamApiService;
    private readonly IDialogService _dialogService;
    private string _currentDownloadMode = "DepotKey";
    private bool _disposed;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _searchCts;
    private int _searchLanguageVersion;

    // Chinese search retains its English fallback; English requests English names.
    private static (string Cc, string Lang)[] StoreSearchLocales(string language) =>
        LocalizationService.IsTraditional(language)
            ? new[] { ("tw", "tchinese"), ("us", "english") }
            : LocalizationService.IsChinese(language)
                ? new[] { ("cn", "schinese"), ("us", "english") }
                : new[] { ("us", "english") };

    [ObservableProperty]
    private string _gameId = string.Empty;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private bool _isSearchEmptyVisible;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _statusMessage = L.Get("Ruku_Ready");

    [ObservableProperty]
    private bool _includeDlc = true;

    [ObservableProperty]
    private bool _pinManifest;

    [ObservableProperty]
    private bool _fetchNameComments;

    public bool IsLocalCacheMode => _currentDownloadMode == "DepotKey";
    public string CurrentDataSourceLabel => _currentDownloadMode switch
    {
        "DepotKey" => L.Get("Ruku_LocalCache"),
        _ => L.Get("Ruku_RemoteManifest")
    };

    /// <summary>上次更新本地缓存的时间；仅本地缓存仓库模式显示，远程仓库为空。</summary>
    public string LastUpdateTimeText
    {
        get
        {
            if (!IsLocalCacheMode) return "";
            var time = _depotService.GetLastUpdateTime(_currentDownloadMode);
            return time == null ? L.Get("Ruku_CacheNotUpdated") : L.Get("Ruku_LastUpdated", time.Value.ToString("MM-dd HH:mm"));
        }
    }

    public ObservableCollection<FoundGame> SearchResults { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    // 小黑盒热门榜单：会话内临时展示，封面名字不落盘（加载成功失败都不写日志文件）
    public ObservableCollection<RankGame> PopularRanking { get; } = new();
    public ObservableCollection<RankGame> RecommendRanking { get; } = new();

    [ObservableProperty]
    private bool _showRanking = true;

    [ObservableProperty]
    private bool _isRankingLoading;

    private CancellationTokenSource? _rankingCts;
    private CancellationTokenSource? _rankingNamesCts;

    // 榜单与日志区互斥：开着开关、日志为空、任一榜单有数据时才展示榜单区
    public bool IsRankingVisible => ShowRanking && LogLines.Count == 0 &&
        (PopularRanking.Count > 0 || RecommendRanking.Count > 0);

    public ScriptDownloadViewModel(ISteamPathService steamPathService, ISteamDepotService depotService, ISettingsService settingsService, IHttpClientProvider httpClientProvider, ISteamApiService steamApiService, IDialogService dialogService)
    {
        _steamPathService = steamPathService;
        _depotService = depotService;
        _settingsService = settingsService;
        _httpClientProvider = httpClientProvider;
        _steamApiService = steamApiService;
        _dialogService = dialogService;
        var bootSettings = _settingsService.Load();
        _currentDownloadMode = bootSettings.DownloadMode;
        ShowRanking = bootSettings.ShowRanking;
        _settingsService.SettingsChanged += OnSettingsChanged;
        _depotService.AllSourcesUpdated += OnAllSourcesUpdated;
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
        SearchResults.CollectionChanged += (_, _) => RefreshSearchEmptyVisible();
        LogLines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsRankingVisible));
        PopularRanking.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsRankingVisible));
        RecommendRanking.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsRankingVisible));
        OnPropertyChanged(nameof(LastUpdateTimeText));
    }

    // 搜过但无结果才显示空提示；切页清空由 MainWindow 调 ResetSearchState 复位
    public void ResetSearchState()
    {
        HasSearched = false;
        RefreshSearchEmptyVisible();
    }

    private void RefreshSearchEmptyVisible()
        => IsSearchEmptyVisible = HasSearched && SearchResults.Count == 0 && !IsSearching;

    private void OnSettingsChanged(AppSettings settings)
    {
        if (_currentDownloadMode == settings.DownloadMode && ShowRanking == settings.ShowRanking) return;
        _currentDownloadMode = settings.DownloadMode;
        ShowRanking = settings.ShowRanking;
        OnPropertyChanged(nameof(IsLocalCacheMode));
        OnPropertyChanged(nameof(CurrentDataSourceLabel));
        OnPropertyChanged(nameof(LastUpdateTimeText));
    }

    partial void OnShowRankingChanged(bool value) => OnPropertyChanged(nameof(IsRankingVisible));

    // 进页刷新榜单：首次进页（或之前没拉到）且开着开关时懒加载；切页离开 MainWindow 会清空日志，回来自动复现
    public void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(IsRankingVisible));
        if (ShowRanking && (PopularRanking.Count == 0 || RecommendRanking.Count == 0) && !IsRankingLoading)
            _ = LoadRankingAsync();
        else if (ShowRanking && !IsRankingLoading && _rankingNamesCts == null)
            _ = RefreshRankingNamesAsync();
    }

    private async Task LoadRankingAsync()
    {
        if (_disposed) return;
        try { _rankingCts?.Cancel(); } catch { }
        try { _rankingCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _rankingCts = cts;
        IsRankingLoading = true;
        try
        {
            // 热门池按页拉满后切分：头部直出热门榜单，剩余洗牌抽取为你推荐，两排不重样
            var pool = await XiaoHeiHeService.GetPopularPoolAsync(120, ct);
            ct.ThrowIfCancellationRequested();
            PopularRanking.Clear();
            foreach (var g in pool.Take(10))
                PopularRanking.Add(g);
            var rest = pool.Skip(PopularRanking.Count).ToList();
            var rng = Random.Shared;
            for (var i = rest.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (rest[i], rest[j]) = (rest[j], rest[i]);
            }
            RecommendRanking.Clear();
            foreach (var g in rest.Take(10))
                RecommendRanking.Add(g);
            _ = RefreshRankingNamesAsync();
            // 只进 app.log 不进 LogLines：写 UI 日志会触发榜单隐藏规则
            LogService.Info(L.Get("LogCat_Home"), L.Get("Ruku_RankLoadedLog", PopularRanking.Count, RecommendRanking.Count));
            if (PopularRanking.Count == 0 && RecommendRanking.Count == 0)
                StatusMessage = L.Get("Ruku_RankEmpty");
        }
        catch (OperationCanceledException)
        {
            // 切页/退出打断，不管
        }
        catch (Exception ex)
        {
            StatusMessage = L.Get("Ruku_RankLoadFailed", ex.Message);
            LogService.Warn(L.Get("LogCat_Home"), L.Get("Ruku_RankLoadFailed", ex.Message));
        }
        finally
        {
            IsRankingLoading = false;
            if (ReferenceEquals(_rankingCts, cts))
            {
                try { _rankingCts?.Dispose(); } catch { }
                _rankingCts = null;
            }
            else
            {
                try { cts.Dispose(); } catch { }
            }
        }
    }

    // 榜单卡片一键入库：和搜索结果走同一个入库流程；入库开始即清日志写日志，榜单自动隐藏
    [RelayCommand]
    private async Task DownloadRankGameAsync(RankGame? game)
    {
        if (game == null || IsDownloading) return;
        await ExecuteDownloadAsync(game.AppId.ToString());
    }

    private void OnAllSourcesUpdated()
    {
        Application.Current.Dispatcher.Invoke(() => OnPropertyChanged(nameof(LastUpdateTimeText)));
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalizationService.CurrentLanguage)) return;
        _searchLanguageVersion++;
        try { _searchCts?.Cancel(); } catch { }
        SearchResults.Clear();
        if (HasSearched && !IsSearching && !IsDownloading) _ = SearchAsync();
        OnPropertyChanged(nameof(CurrentDataSourceLabel));
        OnPropertyChanged(nameof(LastUpdateTimeText));
        RefreshRankingTexts();
        _ = RefreshRankingNamesAsync();
    }

    private async Task RefreshRankingNamesAsync()
    {
        try { _rankingNamesCts?.Cancel(); } catch { }
        if (_disposed || LocalizationService.IsChinese(LocalizationService.Instance.CurrentLanguage)) return;

        // Resolve only the displayed cards, retaining successful names across
        // language switches without fetching or reshuffling the ranking again.
        var games = PopularRanking.Concat(RecommendRanking)
            .Where(g => string.IsNullOrWhiteSpace(g.EnglishName)).ToList();
        if (games.Count == 0) return;

        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        _rankingNamesCts = cts;
        using var gate = new SemaphoreSlim(4);
        try
        {
            await Task.WhenAll(games.Select(async game =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lookupCts.CancelAfter(TimeSpan.FromSeconds(15));
                    var (name, _, _) = await GetAppNameAsync(game.AppId, lookupCts.Token, "en");
                    if (string.IsNullOrWhiteSpace(name))
                        name = await _steamApiService.GetFallbackGameNameAsync(game.AppId, lookupCts.Token);
                    lookupCts.Token.ThrowIfCancellationRequested();
                    ct.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(name) && ReferenceEquals(_rankingNamesCts, cts))
                    {
                        SetRankingEnglishName(PopularRanking, game, name);
                        SetRankingEnglishName(RecommendRanking, game, name);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // An unavailable name must not prevent other cards from loading.
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogService.Warn(L.Get("LogCat_Home"), L.Get("Ruku_StoreApiFailed", game.AppId, "english", ex.Message));
                }
                finally
                {
                    gate.Release();
                }
            }));
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_rankingNamesCts, cts)) _rankingNamesCts = null;
            cts.Dispose();
        }
    }

    private static void SetRankingEnglishName(ObservableCollection<RankGame> ranking, RankGame game, string name)
    {
        var index = ranking.IndexOf(game);
        if (index >= 0) ranking[index] = game with { EnglishName = name };
    }

    // Replace notifications refresh both the name and follower text for the language.
    private void RefreshRankingTexts()
    {
        for (var i = 0; i < PopularRanking.Count; i++) PopularRanking[i] = PopularRanking[i];
        for (var i = 0; i < RecommendRanking.Count; i++) RecommendRanking[i] = RecommendRanking[i];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _searchCts?.Cancel(); } catch { }
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _depotService.AllSourcesUpdated -= OnAllSourcesUpdated;
        LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
        try { _downloadCts?.Cancel(); } catch { }
        _downloadCts?.Dispose();
        _downloadCts = null;
        try { _batchImportCts?.Cancel(); } catch { }
        _batchImportCts = null;
        try { _rankingCts?.Cancel(); } catch { }
        try { _rankingCts?.Dispose(); } catch { }
        _rankingCts = null;
        try { _rankingNamesCts?.Cancel(); } catch { }
        _rankingNamesCts = null;
    }

    // 切页离开时由 MainWindow 调用：在飞的入库任务取消，UI 已清空不再有幽灵进度
    public void CancelDownload()
    {
        try { _downloadCts?.Cancel(); } catch { }
    }

    // ==================== 链接批量入库（新增功能，不影响单个入库流程） ====================

    private CancellationTokenSource? _batchImportCts;

    /// <summary>批量入库是否进行中（拖拽入库与链接窗口共用门控）。</summary>
    public bool IsBatchImporting => _batchImportCts != null;

    /// <summary>取消批量入库。</summary>
    public void CancelBatchImport()
    {
        try { _batchImportCts?.Cancel(); } catch { }
        // 当前那个游戏走的是单条下载的令牌，只停批量循环的话它会继续跑完整条管线
        CancelDownload();
    }

    /// <summary>
    /// 从多行文本解析 AppID：支持商店/社区/steamdb 的 /app/&lt;id&gt; 链接与纯数字行，
    /// 去重保序，忽略无效行；范围与单个入库一致（1..int.MaxValue）。
    /// </summary>
    public static IReadOnlyList<int> ParseAppIds(string? text)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var seen = new HashSet<int>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\0');
            if (line.Length == 0) continue;
            // 一行里可能挤了多个链接（浏览器拖拽/粘贴常见），全部取出，
            // 只认第一个会漏掉后面的
            var matches = Regex.Matches(line, @"/app/(\d+)", RegexOptions.IgnoreCase);
            if (matches.Count > 0)
            {
                foreach (Match m in matches)
                {
                    if (int.TryParse(m.Groups[1].Value, out var linkedId) && linkedId > 0 && seen.Add(linkedId))
                        result.Add(linkedId);
                }
                continue;
            }

            if (!int.TryParse(line, out var appId) || appId <= 0) continue;
            if (seen.Add(appId)) result.Add(appId);
        }
        return result;
    }

    /// <summary>按顺序批量入库：逐个复用 ExecuteDownloadAsync 既有管线（日志/覆盖确认/DLC 等行为不变）。</summary>
    public async Task ImportAppIdsAsync(IReadOnlyList<int> appIds)
    {
        if (appIds == null || appIds.Count == 0 || _disposed) return;
        if (IsDownloading || IsBatchImporting)
        {
            StatusMessage = L.Get("Ruku_LinkBusy");
            return;
        }
        var cts = new CancellationTokenSource();
        _batchImportCts = cts;
        var processed = 0;
        var ready = 0;
        var cancelled = false;
        try
        {
            var luaFolder = _steamPathService.GetLuaFolder();
            LogLines.Clear();
            for (var i = 0; i < appIds.Count; i++)
            {
                if (cts.IsCancellationRequested || _disposed) { cancelled = true; break; }

                var appId = appIds[i];
                var luaPath = string.IsNullOrEmpty(luaFolder) ? null : Path.Combine(luaFolder, $"{appId}.lua");
                if (luaPath != null && File.Exists(luaPath))
                {
                    // 已存在就别再问一遍：连着一批都已存在时会弹几十个框，
                    // 而且单条管线点「不覆盖」是直接返回，外层分不清是成功还是跳过
                    AddLog(L.Get("Ruku_LinkBatchSkip", appId));
                    continue;
                }

                await ExecuteDownloadAsync(appId.ToString(),
                    L.Get("Ruku_LinkBatchProgress", i + 1, appIds.Count));
                if (cts.IsCancellationRequested || _disposed) { cancelled = true; break; }

                processed++;
                if (luaPath != null && File.Exists(luaPath)) ready++;
            }
            if (_disposed) return;
            if (cancelled) AddLog(L.Get("Ruku_LinkBatchCancelled"));
            AddLog(L.Get("Ruku_LinkBatchDone", processed, appIds.Count, ready));
            StatusMessage = L.Get("Ruku_LinkBatchDone", processed, appIds.Count, ready);
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                AddLog(L.Get("Ruku_TaskError", ex.Message));
                StatusMessage = L.Get("Ruku_ErrorStatus", ex.Message);
            }
        }
        finally
        {
            // 只清自己那一次：取消后立刻开新批次时，旧批次的 finally
            // 不能把新批次的令牌置空，否则新批次就取消不掉了
            if (ReferenceEquals(_batchImportCts, cts)) _batchImportCts = null;
            cts.Dispose();
        }
    }

    /// <summary>拖拽入库入口：先弹确认（列出识别到的游戏数），确认后走批量入库。</summary>
    public async Task ImportAppIdsWithConfirmAsync(IReadOnlyList<int> appIds)
    {
        if (appIds == null || appIds.Count == 0 || _disposed) return;
        if (IsDownloading || IsBatchImporting)
        {
            StatusMessage = L.Get("Ruku_LinkBusy");
            return;
        }
        var ok = await ShowModernConfirmAsync(
            L.Get("Ruku_LinkDropConfirmTitle"),
            L.Get("Ruku_LinkDropConfirmBody", appIds.Count),
            L.Get("Ruku_ImportOne"));
        if (ok) await ImportAppIdsAsync(appIds);
    }

    public record FoundGame(int AppId, string Name, string CoverUrl, List<string>? CoverCandidates = null, string ReleaseDate = "")
    {
        // 副标题：有发售日期拼后面，无则只显示 AppID
        public string DisplaySubtitle => string.IsNullOrEmpty(ReleaseDate)
            ? $"AppID: {AppId}"
            : L.Get("Ruku_SubtitleWithDate", AppId, ReleaseDate);
    }

    // 封面候选去重：首选失败时 UI 按序切换；老模板垫底（新游戏已 404，失败即停）
    private static List<string> CoverCandidates(int appId, params string?[] urls)
    {
        var list = new List<string>();
        foreach (var u in urls)
        {
            if (!string.IsNullOrWhiteSpace(u) && !list.Contains(u))
                list.Add(u);
        }
        var fallback = $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg";
        if (!list.Contains(fallback))
            list.Add(fallback);
        return list;
    }

    private static void ConfigureSteamStoreHeaders(HttpClient client, string language)
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        client.DefaultRequestHeaders.AcceptLanguage.Clear();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language == "schinese" ? "zh-CN,zh;q=0.9" : "en-US,en;q=0.9");
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (IsSearching || _disposed) return;
        var language = LocalizationService.Instance.CurrentLanguage;
        var languageVersion = _searchLanguageVersion;

        var query = GameId?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            StatusMessage = L.Get("Ruku_EnterQuery");
            return;
        }

        IsSearching = true;
        SearchResults.Clear();
        LogLines.Clear();
        AddLog(L.Get("Ruku_Searching", query));

        // Localized Store and fallback sources share a 15-second timeout.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _searchCts = cts;

        try
        {
            // 全链 AppId 都是 int，超 int.MaxValue 的输入无法入库，直接明示而非当游戏名搜
            if (uint.TryParse(query, out var bigId) && bigId > int.MaxValue)
            {
                AddLog(L.Get("Ruku_AppIdOutOfRange", query, int.MaxValue));
                StatusMessage = L.Get("Ruku_AppIdOutOfRangeShort", int.MaxValue);
                return;
            }
            if (int.TryParse(query, out var appId) && appId <= 0)
            {
                AddLog(L.Get("Ruku_AppIdInvalidLog", query));
                StatusMessage = L.Get("Ruku_AppIdMustBePositive");
                return;
            }
            if (appId > 0)
            {
                // Heybox supplies Chinese names; English uses the localized Steam Store.
                (string? name, string? headerImage, string releaseDate) = (null, null, "");
                if (LocalizationService.IsChinese(language))
                    (name, headerImage, releaseDate) = await XiaoHeiHeService.GetGameDetailAsync(appId, cts.Token);
                if (name == null)
                    (name, headerImage, releaseDate) = await GetAppNameAsync(appId, cts.Token, language);
                // 商店下架的游戏 appdetails 无数据，用备用源再捞一次名字
                if (name == null)
                {
                    name = await _steamApiService.GetFallbackGameNameAsync(appId, cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    if (name != null)
                        AddLog(L.Get("Ruku_FallbackName", name));
                }
                cts.Token.ThrowIfCancellationRequested();
                if (_disposed || languageVersion != _searchLanguageVersion) return;
                if (name != null)
                {
                    // header_image 为哈希 CDN 完整 URL；缺失时回退老模板（对早期游戏仍有效）
                    var coverUrl = !string.IsNullOrWhiteSpace(headerImage)
                        ? headerImage
                        : $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg";
                    SearchResults.Add(new FoundGame(appId, name, coverUrl,
                        CoverCandidates(appId, coverUrl), releaseDate));
                    AddLog(L.Get("Ruku_FoundLog", name, appId));
                    StatusMessage = L.Get("Ruku_FoundStatus", name);
                }
                else
                {
                    // 所有名源都查不到（如已下架且社区页也被清）：名字只是展示用，
                    // 仓库密钥走独立接口，用 AppID 占位放行，不挡入库
                    AddLog(L.Get("Ruku_NoNameLog", appId));
                    SearchResults.Add(new FoundGame(
                        appId,
                        $"AppID: {appId}",
                        $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg",
                        CoverCandidates(appId)));
                    StatusMessage = L.Get("Ruku_NoNameStatus");
                }
            }
            else
            {
                await SearchByNameAsync(query, cts.Token, language);
            }
        }
        catch (OperationCanceledException)
        {
            if (_disposed || languageVersion != _searchLanguageVersion) return;
            AddLog(L.Get("Ruku_SearchTimeoutLog"));
            AddLog(L.Get("Ruku_SearchTimeoutTip"));
            StatusMessage = L.Get("Ruku_SearchTimeoutStatus");
        }
        catch (Exception ex)
        {
            if (_disposed || languageVersion != _searchLanguageVersion) return;
            AddLog(L.Get("Ruku_SearchError", ex.Message));
            StatusMessage = L.Get("Ruku_SearchError", ex.Message);
        }
        finally
        {
            IsSearching = false;
            HasSearched = true;
            RefreshSearchEmptyVisible();
            if (ReferenceEquals(_searchCts, cts)) _searchCts = null;
            if (!_disposed && languageVersion != _searchLanguageVersion && !IsDownloading) _ = SearchAsync();
        }
    }

    private async Task<(string? Name, string? HeaderImage, string ReleaseDate)> GetAppNameAsync(int appId, CancellationToken ct = default, string? language = null)
    {
        // Follow the app language, with English fallback for Chinese requests.
        // Steam 会对合服/改 ID 的游戏返回重定向后的 AppID 做 key，
        // 精确 key 命中失败时取首个 success 项（如 3669870 返回的 key 是 4760190）
        var nameLanguage = language ?? LocalizationService.Instance.CurrentLanguage;
        foreach (var lang in LocalizationService.IsTraditional(nameLanguage)
                     ? new[] { "tchinese", "english" }
                     : LocalizationService.IsChinese(nameLanguage) ? new[] { "schinese", "english" } : new[] { "english" })
        {
            try
            {
                var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={lang}";
                var json = await _httpClientProvider.SendWithProxyRetryAsync(
                    $"script-steam-store-{lang}",
                    TimeSpan.FromSeconds(10),
                    client => client.GetStringAsync(url, ct),
                    client => ConfigureSteamStoreHeaders(client, lang));

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    // 精确 key 优先；精确 key 缺席时才采纳其他 success 项（纯重定向场景），
                    // 避免精确 key 存在但无数据时串到别的游戏
                    var candidates = new List<JsonElement>();
                    if (doc.RootElement.TryGetProperty(appId.ToString(), out var exact))
                    {
                        candidates.Add(exact);
                    }
                    else
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.Object &&
                                prop.Value.TryGetProperty("success", out var s) && s.GetBoolean())
                                candidates.Add(prop.Value);
                        }
                    }
                    foreach (var root in candidates)
                    {
                        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("name", out var name))
                            continue;
                        var headerImage = data.TryGetProperty("header_image", out var img)
                            ? img.GetString()
                            : null;
                        var releaseDate = data.TryGetProperty("release_date", out var rd) &&
                            rd.ValueKind == JsonValueKind.Object && rd.TryGetProperty("date", out var dt) &&
                            dt.ValueKind == JsonValueKind.String
                            ? dt.GetString() ?? ""
                            : "";
                        var gameName = name.GetString();
                        if (!string.IsNullOrWhiteSpace(gameName))
                            return (gameName, headerImage, releaseDate.Trim());
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Warn(L.Get("LogCat_Home"), L.Get("Ruku_StoreApiFailed", appId, lang, ex.Message));
            }
        }
        return (null, null, "");
    }

    private async Task SearchByNameAsync(string name, CancellationToken ct, string language)
    {
        // 中文名搜索走 keylol 的 Steam 数据库镜像：小黑盒搜索已加登录校验不可用，
        // 它同样返回中文名，且不需要登录
        var heiHe = LocalizationService.IsChinese(language)
            ? await SteamDbKeylolService.SearchByNameAsync(name, ct) : new List<HeiHeGame>();
        ct.ThrowIfCancellationRequested();
        if (heiHe.Count > 0)
        {
            var heiCount = Math.Min(heiHe.Count, 10);
            for (var i = 0; i < heiCount; i++)
                SearchResults.Add(new FoundGame(heiHe[i].AppId, heiHe[i].Name, heiHe[i].CoverUrl, heiHe[i].CoverCandidates, heiHe[i].ReleaseDate));
            AddLog(L.Get("Ruku_MatchCount", heiCount));
            StatusMessage = L.Get("Ruku_MatchCount", heiCount);
            return;
        }

        // Query locales in the order selected for the current app language.
        foreach (var (cc, lang) in StoreSearchLocales(language))
        {
            var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(name)}&cc={cc}&l={lang}";
            string json;
            try
            {
                json = await _httpClientProvider.SendWithProxyRetryAsync(
                    $"script-steam-store-{lang}",
                    TimeSpan.FromSeconds(10),
                    client => client.GetStringAsync(url, ct),
                    client => ConfigureSteamStoreHeaders(client, lang));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 单组请求失败则尝试下一组参数
                continue;
            }

            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.GetProperty("items");

            if (items.GetArrayLength() == 0)
                continue;

            var startIndex = SearchResults.Count;
            int count = Math.Min(items.GetArrayLength(), 10);
            for (int i = 0; i < count; i++)
            {
                var item = items[i];
                var appId = item.GetProperty("id").GetInt32();
                var gameName = item.GetProperty("name").GetString() ?? name;

                string coverUrl;
                // tiny_image 为哈希 CDN 完整 URL（storesearch 实际返回的封面字段，新游戏必需）
                if (item.TryGetProperty("tiny_image", out var tinyImg) && !string.IsNullOrEmpty(tinyImg.GetString()))
                {
                    coverUrl = tinyImg.GetString()!;
                }
                else if (item.TryGetProperty("large_image", out var largeImg) && !string.IsNullOrEmpty(largeImg.GetString()))
                {
                    coverUrl = largeImg.GetString()!;
                }
                else if (item.TryGetProperty("small_image", out var smallImg) && !string.IsNullOrEmpty(smallImg.GetString()))
                {
                    coverUrl = smallImg.GetString()!;
                }
                else
                {
                    coverUrl = $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg";
                }

                SearchResults.Add(new FoundGame(appId, gameName, coverUrl,
                    CoverCandidates(appId, coverUrl)));
            }

            // storesearch 的结果没有发售日期，按 AppID 再向 appdetails 要一份
            await FillStoreSearchReleaseDatesAsync(startIndex, count, lang, ct);

            AddLog(L.Get("Ruku_MatchCount", count));
            StatusMessage = L.Get("Ruku_MatchCount", count);
            return;
        }

        AddLog(L.Get("Ruku_NoMatch"));
        StatusMessage = L.Get("Ruku_NoMatch");
    }

    // storesearch 结果只有名字/封面/价格，发售日期要按 AppID 单独向 appdetails 只取 release_date。
    // 并发补齐，语言跟随本次 storesearch 命中的 locale（日期格式与名称语言一致）；
    // 单条失败只丢这一条的日期（副标题就只显示 AppID），不影响整批结果
    private async Task FillStoreSearchReleaseDatesAsync(int startIndex, int count, string lang, CancellationToken ct)
    {
        if (count <= 0) return;
        var appIds = new int[count];
        for (var i = 0; i < count; i++) appIds[i] = SearchResults[startIndex + i].AppId;

        var dates = new string?[count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (i, token) =>
        {
            try
            {
                var appId = appIds[i];
                var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={lang}&filters=release_date";
                var json = await _httpClientProvider.SendWithProxyRetryAsync(
                    $"script-steam-store-{lang}",
                    TimeSpan.FromSeconds(4),
                    client => client.GetStringAsync(url, token),
                    client => ConfigureSteamStoreHeaders(client, lang),
                    maxAttempts: 1);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty(appId.ToString(), out var entry)
                    && entry.TryGetProperty("data", out var data)
                    && data.TryGetProperty("release_date", out var rd)
                    && rd.ValueKind == JsonValueKind.Object
                    && rd.TryGetProperty("date", out var dt)
                    && dt.ValueKind == JsonValueKind.String)
                    dates[i] = (dt.GetString() ?? "").Trim();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 单条查询失败就保持无日期
            }
        });

        for (var i = 0; i < count; i++)
        {
            if (string.IsNullOrEmpty(dates[i])) continue;
            var index = startIndex + i;
            if (index < SearchResults.Count && SearchResults[index].AppId == appIds[i])
                SearchResults[index] = SearchResults[index] with { ReleaseDate = dates[i]! };
        }
    }

    [RelayCommand]
    private async Task DownloadGameAsync(FoundGame game)
    {
        if (game == null || IsDownloading) return;
        await ExecuteDownloadAsync(game.AppId.ToString());
    }

    private Task<bool> ShowModernConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
        => _dialogService.ShowConfirmAsync(title, message, primaryText ?? L.Get("Common_Confirm"), closeText ?? L.Get("Common_Cancel"));

    private async Task ExecuteDownloadAsync(string gameId, string? batchProgress = null)
    {
        // 新下载先取消旧的（IsDownloading 门控下旧任务理论上已结束，这里防幽灵任务）
        CancelDownload();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        var ct = cts.Token;
        IsDownloading = true;
        // 批量入库要留着前面的记录，只看最后一条的话出了问题无从查起；
        // 单条入库每次都从空开始，和原来的观感一致
        if (string.IsNullOrEmpty(batchProgress)) LogLines.Clear();
        AddLog(L.Get("Ruku_ProcessStart", gameId));
        AddLog(L.Get("Ruku_CurrentSource", CurrentDataSourceLabel));
        AddLog("=".PadRight(50, '='));
        if (!string.IsNullOrEmpty(batchProgress)) AddLog(batchProgress);

        try
        {
            if (uint.TryParse(gameId, out var bigId) && bigId > int.MaxValue)
            {
                AddLog(L.Get("Ruku_GameIdOutOfRange", gameId, int.MaxValue));
                StatusMessage = L.Get("Ruku_GameIdOutOfRangeShort", int.MaxValue);
                return;
            }
            if (!int.TryParse(gameId, out int appId) || appId <= 0)
            {
                AddLog(L.Get("Ruku_InvalidGameId"));
                StatusMessage = L.Get("Ruku_InvalidGameId");
                return;
            }

            var luaFolder = _steamPathService.GetLuaFolder();
            if (string.IsNullOrEmpty(luaFolder))
            {
                AddLog(L.Get("Ruku_NoSteamPathLog"));
                StatusMessage = L.Get("Ruku_NoSteamPathStatus");
                return;
            }

            if (!Directory.Exists(luaFolder))
            {
                Directory.CreateDirectory(luaFolder);
                AddLog(L.Get("Ruku_DirCreated", luaFolder));
            }
            else
            {
                AddLog(L.Get("Ruku_TargetDir", luaFolder));
            }

            if (IsLocalCacheMode)
            {
                // 本地生成目标固定：已存在则先确认，避免耗时查询后直接覆盖旧档
                var targetLua = Path.Combine(luaFolder, $"{appId}.lua");
                if (File.Exists(targetLua))
                {
                    var overwrite = await ShowModernConfirmAsync(
                        L.Get("Ruku_OverwriteTitle"),
                        L.Get("Ruku_OverwriteBody", appId),
                        L.Get("Ruku_Overwrite"));
                    if (!overwrite)
                    {
                        AddLog(L.Get("Ruku_CancelledKeep"));
                        StatusMessage = L.Get("Ruku_CancelledStatus");
                        return;
                    }
                }
                await ExecuteDepotKeyDownloadAsync(appId, ct);
            }
            else
            {
                await ExecuteRemoteDownloadAsync(gameId, luaFolder, ct);
            }
        }
        catch (OperationCanceledException)
        {
            AddLog(L.Get("Ruku_CancelledStatus"));
            StatusMessage = L.Get("Ruku_CancelledStatus");
        }
        catch (Exception ex)
        {
            AddLog(L.Get("Ruku_TaskError", ex.Message));
            StatusMessage = L.Get("Ruku_ErrorStatus", ex.Message);
        }
        finally
        {
            IsDownloading = false;
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts?.Dispose();
                _downloadCts = null;
            }
            else
            {
                cts.Dispose();
            }
        }
    }

    // 查询失败消息把异常链里层的原因也带上：HttpRequestException 的外层消息只说“看内层异常”，
    // 真正的原因（证书校验失败、连接被重置）在最内层
    private static string DescribeQueryError(Exception ex)
    {
        var outer = ex.InnerException?.Message;
        if (string.IsNullOrWhiteSpace(outer)) outer = ex.Message;
        var deepest = ex;
        while (deepest.InnerException != null) deepest = deepest.InnerException;
        if (string.IsNullOrWhiteSpace(deepest.Message) || deepest.Message == outer) return outer;
        return $"{outer} → {deepest.Message}";
    }

    // 主仓库为空时的成因区分提示：未发售 / 暂无数据 / 查询失败（查询失败返回 null）
    private async Task<string> GetEmptyDepotsReasonAsync(int appId)
    {
        return await _steamApiService.IsComingSoonAsync(appId) switch
        {
            true => L.Get("Ruku_NotReleased"),
            false => L.Get("Ruku_NoDepotData"),
            _ => L.Get("Ruku_QueryDepotFailed")
        };
    }

    private async Task ExecuteDepotKeyDownloadAsync(int appId, CancellationToken ct)
    {
        _depotService.UseDataSource(_currentDownloadMode);

        AddLog(L.Get("Ruku_QueryingDepots"));
        DepotQueryResult? queryResult = null;
        try
        {
            queryResult = await _depotService.QueryAppAsync(appId, ct);
        }
        catch (TimeoutException ex)
        {
            // 只有超时才补一次：用户取消走下面的 OCE 分支直接停，不再浪费一次查询
            AddLog(L.Get("Ruku_QueryRetry", ex.Message));
            try
            {
                queryResult = await _depotService.QueryAppAsync(appId, ct);
            }
            catch (TimeoutException ex2)
            {
                AddLog(L.Get("Ruku_QueryFailedLog", ex2.Message));
                StatusMessage = L.Get("Ruku_QueryTimeoutStatus");
                return;
            }
            catch (OperationCanceledException)
            {
                // 重试中用户取消：外层 ExecuteDownloadAsync 会报"入库已取消"，这里直接透出
                throw;
            }
            catch (Exception ex2)
            {
                AddLog(L.Get("Ruku_QueryFailedLog", DescribeQueryError(ex2)));
                StatusMessage = L.Get("Ruku_QueryFailedStatus");
                return;
            }
        }
        catch (OperationCanceledException)
        {
            AddLog(L.Get("Ruku_QueryCancelled"));
            StatusMessage = L.Get("Ruku_QueryCancelled");
            return;
        }
        catch (Exception ex)
        {
            AddLog(L.Get("Ruku_QueryErrorLog", DescribeQueryError(ex)));
            StatusMessage = L.Get("Ruku_QueryFailedStatus");
            return;
        }

        if (queryResult == null)
        {
            var reason = await GetEmptyDepotsReasonAsync(appId);
            AddLog(L.Get("Ruku_QueryFailedLog", reason));
            StatusMessage = L.Get("Ruku_QueryFailedStatus");
            return;
        }
        if (queryResult.UsedSteamKitFallback) AddLog(L.Get("Ruku_QueryFallbackUsed"));
        AddLog(L.Get("Ruku_QueryDoneLog", queryResult.AppName));
        AddLog(L.Get("Ruku_MainDepots", queryResult.GameDepots.Count));
        AddLog(L.Get("Ruku_TotalDlc", queryResult.DlcAppIds.Count));
        if (!string.IsNullOrEmpty(queryResult.StoreDlcError))
            AddLog(L.Get("Ruku_StoreDlcFailed", queryResult.StoreDlcError));

        // SteamKit2 兜底后主仓库仍为空：token 保护已在兜底中处理，
        // 剩余成因为未发售或数据暂缺，继续生成只会得到无密钥的空清单，直接终止
        if (queryResult.GameDepots.Count == 0)
        {
            var reason = await GetEmptyDepotsReasonAsync(appId);
            AddLog(L.Get("Ruku_GenAborted", reason));
            StatusMessage = L.Get("Ruku_GenFailed");
            return;
        }

        AddLog(L.Get("Ruku_DownloadingKeys"));
        var keyReady = await _depotService.EnsureKeyFilesAsync(ct);
        if (!keyReady)
        {
            AddLog(L.Get("Ruku_KeyDownloadFailed"));
            StatusMessage = L.Get("Ruku_KeyDownloadFailed");
            return;
        }
        AddLog(L.Get("Ruku_KeysReady"));

        AddLog(L.Get("Ruku_GeneratingLua"));
        string? luaPath;
        int includedDlc = -1;
        try
        {
            if (IncludeDlc && queryResult.DlcAppIds.Count > 0)
            {
                // DLC 信息获取进度（每 5 个一报，收尾必报），长等待不再零日志
                var dlcProgress = new Progress<(int Done, int Total)>(p =>
                {
                    if (p.Done == p.Total || p.Done % 5 == 0)
                        AddLog(L.Get("Ruku_DlcProgress", p.Done, p.Total));
                });
                luaPath = await _depotService.GenerateLuaWithDlcAsync(appId, ct, pinManifest: PinManifest, dlcProgress: dlcProgress, fetchNames: FetchNameComments);
                if (!string.IsNullOrEmpty(luaPath) && File.Exists(luaPath))
                {
                    var content = await File.ReadAllTextAsync(luaPath);
                    var included = queryResult.DlcAppIds.Count(id =>
                        Regex.IsMatch(content, $@"\badd(?:app|token)id\(\s*{id}\s*[,\)]", RegexOptions.IgnoreCase));
                    includedDlc = included;
                    AddLog(L.Get("Ruku_DlcIncluded", included, queryResult.DlcAppIds.Count));
                    if (included < queryResult.DlcAppIds.Count)
                        AddLog(L.Get("Ruku_DlcMissingKeys", queryResult.DlcAppIds.Count - included));
                }
                else
                {
                    AddLog(L.Get("Ruku_DlcIncluded", queryResult.DlcAppIds.Count, queryResult.DlcAppIds.Count));
                }
            }
            else
            {
                if (!IncludeDlc && queryResult.DlcAppIds.Count > 0)
                    AddLog(L.Get("Ruku_DlcSkipped", queryResult.DlcAppIds.Count));
                luaPath = await _depotService.GenerateLuaAsync(appId, ct, pinManifest: PinManifest, fetchNames: FetchNameComments);
            }
        }
        catch (InvalidOperationException ex)
        {
            AddLog(ex.Message);
            StatusMessage = L.Get("Ruku_KeyNotRecorded");
            return;
        }

        if (string.IsNullOrEmpty(luaPath))
        {
            AddLog(L.Get("Ruku_GenLuaFailed"));
            StatusMessage = L.Get("Ruku_GenFailed");
            return;
        }

        AddLog(L.Get("Ruku_LuaSaved", luaPath));
        AddLog(L.Get("Ruku_ImportSuccessLog", Path.GetFileName(luaPath)));
        StatusMessage = includedDlc >= 0 && includedDlc < queryResult.DlcAppIds.Count
            ? L.Get("Ruku_ImportSuccessPartial", queryResult.AppName, includedDlc, queryResult.DlcAppIds.Count)
            : L.Get("Ruku_ImportSuccess", queryResult.AppName);
    }

    private async Task ExecuteRemoteDownloadAsync(string gameId, string luaFolder, CancellationToken ct)
    {
        AddLog(L.Get("Ruku_FetchingUrl"));
        var shortCode = await GetShortCodeAsync(gameId, ct);
        if (string.IsNullOrEmpty(shortCode))
        {
            AddLog(L.Get("Ruku_ShortCodeFailed"));
            StatusMessage = L.Get("Ruku_ShortCodeFailed");
            return;
        }
        AddLog(L.Get("Ruku_GotShortCode", shortCode));

        AddLog(L.Get("Ruku_StartDownload"));
        // 固定名 zip 会被并发/残留互覆盖，Guid 隔离；finally 必删
        var zipPath = Path.Combine(Path.GetTempPath(), $"steam_lua_{gameId}_{Guid.NewGuid():N}.zip");
        var luaCount = 0;
        try
        {
            bool success;
            try
            {
                success = await DownloadFileAsync(shortCode, zipPath, ct);
            }
            catch (RemotePackageMissingException)
            {
                // 远程仓库没有收录这个游戏，属于正常业务结果，不当成故障
                AddLog(L.Get("Ruku_PackageMissingLog", gameId));
                StatusMessage = L.Get("Ruku_PackageMissingStatus", gameId);
                return;
            }
            if (!success)
            {
                AddLog(L.Get("Ruku_DownloadFailed"));
                StatusMessage = L.Get("Ruku_DownloadFailed");
                return;
            }
            AddLog(L.Get("Ruku_DownloadDone"));

            AddLog(L.Get("Ruku_Extracting"));
            luaCount = ExtractLuaFiles(zipPath, luaFolder);
            AddLog(L.Get("Ruku_CleanTemp"));
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        }

        if (luaCount > 0)
        {
            AddLog(L.Get("Ruku_ImportDoneLog", luaCount));
            StatusMessage = L.Get("Ruku_ImportDoneStatus", luaCount);
        }
        else
        {
            AddLog(L.Get("Ruku_NoLuaFoundLog"));
            StatusMessage = L.Get("Ruku_NoLuaFoundStatus");
        }
    }

    private async Task<string?> GetShortCodeAsync(string gameId, CancellationToken ct)
    {
        var targetUrl = $"https://steamgames554.s3.us-east-1.amazonaws.com/{gameId}.zip";
        var payload = new Dictionary<string, string> { { "url", targetUrl } };

        return await RetryAsync(async () =>
        {
            using var response = await _httpClientProvider.SendWithProxyRetryAsync(
                "script-remote-download",
                TimeSpan.FromSeconds(30),
                async client =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, "https://short.walftech.com/api_create_link.php")
                    {
                        Content = new FormUrlEncodedContent(payload)
                    };
                    request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
                    request.Headers.TryAddWithoutValidation("user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/148.0.0.0 Safari/537.36 Edg/148.0.0.0");
                    request.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"148\", \"Microsoft Edge\";v=\"148\", \"Not/A)Brand\";v=\"99\"");
                    request.Headers.TryAddWithoutValidation("accept", "*/*");
                    request.Headers.TryAddWithoutValidation("origin", "https://remlua.com");
                    request.Headers.TryAddWithoutValidation("referer", "https://remlua.com/");
                    return await client.SendAsync(request);
                });
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync();
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.GetProperty("short_code").GetString();
            }
            catch (Exception ex)
            {
                AddLog(L.Get("Ruku_ShortCodeParseFailed", ex.GetType().Name, ex.Message));
                AddLog(L.Get("Ruku_ResponsePreview", json[..Math.Min(json.Length, 500)]));
                return null;
            }
        }, L.Get("Ruku_StepShortCode"), ct);
    }

    private async Task<bool> DownloadFileAsync(string shortCode, string savePath, CancellationToken ct)
    {
        var proxyUrl = $"https://short.walftech.com/proxy.php?short={shortCode}";
        return await RetryAsync(async () =>
        {
            using var response = await _httpClientProvider.SendWithProxyRetryAsync(
                "script-remote-download",
                TimeSpan.FromSeconds(60),
                async client =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, proxyUrl);
                    request.Headers.TryAddWithoutValidation("sec-ch-ua", "\"Chromium\";v=\"148\", \"Microsoft Edge\";v=\"148\", \"Not/A)Brand\";v=\"99\"");
                    request.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
                    request.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
                    request.Headers.TryAddWithoutValidation("upgrade-insecure-requests", "1");
                    request.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
                    request.Headers.TryAddWithoutValidation("sec-fetch-mode", "navigate");
                    request.Headers.TryAddWithoutValidation("sec-fetch-user", "?1");
                    request.Headers.TryAddWithoutValidation("sec-fetch-dest", "document");
                    request.Headers.TryAddWithoutValidation("referer", $"https://short.walftech.com/?id={shortCode}");
                    request.Headers.TryAddWithoutValidation("accept-language", "zh-CN,zh;q=0.9");
                    request.Headers.TryAddWithoutValidation("user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/148.0.0.0 Safari/537.36 Edg/148.0.0.0");
                    return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                });

            // 公共池里没有该游戏的包时，S3/R2 及其代理会回 404/403 或转发成 502/503，
            // 这与网络不通不是一回事：重试没有意义，也不该让用户去查自己的网络。
            // 其余状态码（如 500、429）仍按普通故障走退避重试
            if (!response.IsSuccessStatusCode &&
                RemotePackageMissingException.IsMissingStatus((int)response.StatusCode))
                throw RemotePackageMissingException.FromStatusCode((int)response.StatusCode);

            response.EnsureSuccessStatusCode();

            await using var contentStream = await response.Content.ReadAsStreamAsync();
            await using var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
            await contentStream.CopyToAsync(fileStream);
            fileStream.Flush(true);
            return true;
        }, L.Get("Ruku_StepDownload"), ct);
    }

    // 只管退避等待与 attempt 间检查：在飞请求仍靠原有 60s/15s 超时，不动代理 helper；
    // 取消异常必须直接透出，否则取消会变成重试
    private async Task<T> RetryAsync<T>(Func<Task<T>> action, string stepName, CancellationToken ct, int maxRetries = 3)
    {
        Exception? lastException = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 只有用户取消才透出；在飞请求自身超时（TaskCanceledException）走下面重试
                throw;
            }
            catch (RemotePackageMissingException)
            {
                // 仓库里没有这份包，重试多少次都一样，直接透出以免白等退避
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt >= maxRetries)
                    break;

                var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
                AddLog(L.Get("Ruku_RetryLog", stepName, attempt, ex.GetType().Name, ex.Message, delay.TotalSeconds));
                await Task.Delay(delay, ct);
            }
        }
        AddLog(L.Get("Ruku_RetryGaveUp", stepName, maxRetries));
        throw new HttpRequestException(L.Get("Ruku_RetryThrow", stepName), lastException);
    }

    private int ExtractLuaFiles(string zipPath, string targetDir)
    {
        int count = 0;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    var destPath = Path.Combine(targetDir, Path.GetFileName(entry.FullName));
                    entry.ExtractToFile(destPath, overwrite: true);
                    count++;
                    AddLog(L.Get("Ruku_ImportedEntry", Path.GetFileName(entry.FullName)));
                }
            }
        }
        File.Delete(zipPath);
        return count;
    }

    private const int MaxLogLines = 500;

    private void AddLog(string message)
    {
        LogService.Info(L.Get("LogCat_Home"), message);
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        // 异步投递不阻塞工作线程；顺序与调用序一致
        _ = Application.Current.Dispatcher.InvokeAsync(() =>
        {
            LogLines.Add(line);
            while (LogLines.Count > MaxLogLines)
                LogLines.RemoveAt(0);
        });
    }

    [RelayCommand]
    private async Task RefreshKeyCacheAsync()
    {
        if (IsDownloading) return;
        try
        {
            IsDownloading = true;
            _depotService.UseDataSource(_currentDownloadMode);
            AddLog(L.Get("Ruku_UpdatingKeys", CurrentDataSourceLabel));
            var updateResult = await _depotService.UpdateKeyFilesAsync();

            if (updateResult.Success)
            {
                var depotDelta = updateResult.DepotKeysNewCount - updateResult.DepotKeysOldCount;
                var tokenDelta = updateResult.TokenKeysNewCount - updateResult.TokenKeysOldCount;

                AddLog(L.Get("Ruku_SourceStatusTitle", CurrentDataSourceLabel));
                AddLog(L.Get("Ruku_DepotKeysUpdated", updateResult.DepotKeysOldCount, updateResult.DepotKeysNewCount, depotDelta >= 0 ? "+" : "", depotDelta));
                AddLog(L.Get("Ruku_TokenKeysUpdated", updateResult.TokenKeysOldCount, updateResult.TokenKeysNewCount, tokenDelta >= 0 ? "+" : "", tokenDelta));
                StatusMessage = L.Get("Ruku_KeysUpdatedStatus", CurrentDataSourceLabel);
                OnPropertyChanged(nameof(LastUpdateTimeText));
            }
            else
            {
                AddLog(L.Get("Ruku_UpdateFailedLog"));
                StatusMessage = L.Get("Ruku_UpdateFailedStatus");
            }
        }
        catch (Exception ex)
        {
            AddLog(L.Get("Ruku_UpdateErrorLog", ex.Message));
            StatusMessage = L.Get("Ruku_UpdateFailedStatus");
        }
        finally
        {
            IsDownloading = false;
        }
    }

    // ===== 分享本地密钥 =====
    [ObservableProperty]
    private bool _isSharingKeys;

    // 分享按钮：分享中或入库下载中都不可点
    public bool CanShareLocalKeys => !IsSharingKeys && !IsDownloading;

    partial void OnIsSharingKeysChanged(bool value) => OnPropertyChanged(nameof(CanShareLocalKeys));
    partial void OnIsDownloadingChanged(bool value) => OnPropertyChanged(nameof(CanShareLocalKeys));

    // 确认后把本地账号能合法访问的密钥交给 SteamQD.CLI 与云端比对，只上传服务器缺少的；
    // CLI 放在系统临时目录，有就复用，没有才下载
    [RelayCommand]
    private async Task ShareLocalKeysAsync()
    {
        if (IsSharingKeys || IsDownloading) return;
        // 确认框也在这把锁里：双击时门会把第二个确认框排到后面弹，不锁住就可能再分享一次
        IsSharingKeys = true;
        try
        {
            var confirmed = await _dialogService.ShowConfirmAsync(
                L.Get("Share_Title"), L.Get("Share_ConfirmBody"),
                L.Get("Share_ConfirmOk"), L.Get("Common_Cancel"));
            if (!confirmed) return;

            AddLog(L.Get("Share_StartLog"));
            StatusMessage = L.Get("Share_WorkingStatus");

            var result = await KeyShareService.ShareAsync(_httpClientProvider, AddLog);
            if (!result.Ok)
            {
                AddLog(L.Get("Share_FailedLog", result.Error ?? ""));
                StatusMessage = L.Get("Share_FailedStatus");
                await _dialogService.ShowAlertAsync(L.Get("Share_FailedTitle"), L.Get("Share_FailedBody", result.Error ?? ""));
                return;
            }

            if (result.LocalKeys == 0 && result.LocalTokens == 0)
            {
                AddLog(L.Get("Share_NoKeysLog"));
                StatusMessage = L.Get("Share_NoKeysStatus");
                await _dialogService.ShowAlertAsync(L.Get("Share_NoKeysTitle"), L.Get("Share_NoKeysBody"));
                return;
            }

            if (result.UploadedKeys > 0 || result.UploadedTokens > 0)
            {
                AddLog(L.Get("Share_SuccessLog", result.UploadedKeys, result.UploadedTokens));
                StatusMessage = L.Get("Share_SuccessStatus");
                await _dialogService.ShowAlertAsync(L.Get("Share_SuccessTitle"),
                    L.Get("Share_SuccessBody", result.UploadedKeys, result.UploadedTokens, result.LocalKeys, result.LocalKeys - result.UploadedKeys));
            }
            else
            {
                AddLog(L.Get("Share_NothingLog"));
                StatusMessage = L.Get("Share_NothingStatus");
                await _dialogService.ShowAlertAsync(L.Get("Share_NothingTitle"),
                    L.Get("Share_NothingBody", result.LocalKeys, result.LocalTokens));
            }
        }
        catch (Exception ex)
        {
            AddLog(L.Get("Share_FailedLog", ex.Message));
            StatusMessage = L.Get("Share_FailedStatus");
            await _dialogService.ShowAlertAsync(L.Get("Share_FailedTitle"), L.Get("Share_FailedBody", ex.Message));
        }
        finally
        {
            IsSharingKeys = false;
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        LogLines.Clear();
        SearchResults.Clear();
        // 搜过标记也要复位，否则“未找到匹配”空提示会赖着不走
        ResetSearchState();
        StatusMessage = L.Get("Ruku_LogCleared");
    }
}
