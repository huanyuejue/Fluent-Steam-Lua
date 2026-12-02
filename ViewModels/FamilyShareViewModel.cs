using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamLuaManager.Models;
using SteamLuaManager.Services;

namespace SteamLuaManager.ViewModels;

/// <summary>
/// 家庭共享同时玩页 VM：读取内核 toml 里的开关与 AppId 名单，
/// 把当前账号有访问权的游戏分成「已启用 / 未启用」两组展示。
/// </summary>
public partial class FamilyShareViewModel : ObservableObject, IDisposable
{
    private readonly ISteamPathService _steamPathService;
    private readonly ISteamAchievementService _achievementService;
    private readonly ISteamApiService _steamApiService;

    /// <summary>每次触底追加的数量。列表可能上千条，一次全填会卡住界面。</summary>
    private const int PageSize = 20;

    private List<AchievementGameInfo> _allGames = new();
    private List<AchievementGameInfo> _enabledFiltered = new();
    private List<AchievementGameInfo> _disabledFiltered = new();
    private int _enabledVisible;
    private int _disabledVisible;
    private bool _isLoadingMore;
    // 防 LoadAsync 重入。界面并不显示加载状态，用普通字段就够，
    // 走 ObservableProperty 只会白白发一轮 PropertyChanged
    private bool _isLoading;
    private HashSet<uint> _enabledIds = new();
    private bool _disposed;
    // 加载时给开关赋值会触发一次写回，把同样的值重新写进文件。
    // 用这个标志挡掉，只响应真正的用户切换。
    private bool _suppressSwitchWrite;

    /// <summary>已启用的游戏，按名称排序。</summary>
    public ObservableCollection<AchievementGameInfo> EnabledGames { get; } = new();

    /// <summary>未启用的游戏，按名称排序。</summary>
    public ObservableCollection<AchievementGameInfo> DisabledGames { get; } = new();

    [ObservableProperty]
    private bool _isFamilyShareEnabled;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _enabledCountText = string.Empty;

    [ObservableProperty]
    private string _disabledCountText = string.Empty;

    [ObservableProperty]
    private bool _hasEnabledGames;

    [ObservableProperty]
    private bool _hasDisabledGames;

    // 列表读不出来时给界面的提示。Steam 没开、没登录、内核没装都走这里，
    // 空列表配一句原因比什么都不显示强。
    [ObservableProperty]
    private string _emptyHint = string.Empty;

    [ObservableProperty]
    private bool _hasEmptyHint;

    // 两栏切换：默认看已启用的
    [ObservableProperty]
    private bool _isShowingEnabled = true;

    [ObservableProperty]
    private string _selectedSortOption = "NameAsc";

    /// <summary>下拉框显示的选项。列表实例保持稳定，切语言时只刷新文本。</summary>
    public sealed class SortOption : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly string _displayKey;
        public string Value { get; }

        public SortOption(string displayKey, string value)
        {
            _displayKey = displayKey;
            Value = value;
        }

        public string Display => L.Get(_displayKey);

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public void RefreshDisplay() =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Display)));
    }

    public List<SortOption> SortOptions { get; } = new()
    {
        new("Home_SortNameAsc", "NameAsc"),
        new("Home_SortNameDesc", "NameDesc"),
        new("Home_SortAppIdAsc", "AppIdAsc"),
        new("Home_SortAppIdDesc", "AppIdDesc"),
    };

    // 下拉用对象引用绑定：列表实例稳定后选中项不会因列表变化被清空
    public SortOption? SelectedSortOptionItem
    {
        get => SortOptions.FirstOrDefault(o => o.Value == SelectedSortOption);
        set { if (value != null) SelectedSortOption = value.Value; }
    }

    partial void OnSelectedSortOptionChanged(string value) => ApplyFilter();

    public FamilyShareViewModel(
        ISteamPathService steamPathService,
        ISteamAchievementService achievementService,
        ISteamApiService steamApiService)
    {
        _steamPathService = steamPathService;
        _achievementService = achievementService;
        _steamApiService = steamApiService;

        // 排序下拉的显示名是运行时取词，切语言要让列表重新算一遍文本
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalizationService.CurrentLanguage) || _disposed) return;
        foreach (var option in SortOptions)
            option.RefreshDisplay();
        // 排序项本身不重建，只需让选择器重新取一次选中项
        OnPropertyChanged(nameof(SelectedSortOptionItem));
    }

    partial void OnIsFamilyShareEnabledChanged(bool value)
    {
        if (_suppressSwitchWrite) return;

        if (!_steamPathService.SetFamilyShareEnabled(value))
        {
            LogService.Error(L.Get("Family_LogCategory"), L.Get("Family_WriteFailed"));
            return;
        }

        LogService.Info(L.Get("Family_LogCategory"),
            L.Get(value ? "Family_LogEnabled" : "Family_LogDisabled"));
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        SetEmptyHint(null);

        try
        {
            var steamPath = _steamPathService.DetectSteamPath();
            if (string.IsNullOrEmpty(steamPath))
            {
                SetEmptyHint("Family_NoSteamPath");
                LogService.Warn(L.Get("Family_LogCategory"), L.Get("Family_NoSteamPath"));
                return;
            }

            var configFile = Path.Combine(steamPath, "opensteamtool.toml");
            if (!File.Exists(configFile))
            {
                SetEmptyHint("Family_NoKernelConfig");
                LogService.Warn(L.Get("Family_LogCategory"), L.Get("Family_NoKernelConfig"));
                return;
            }

            _suppressSwitchWrite = true;
            IsFamilyShareEnabled = _steamPathService.GetFamilyShareEnabled();
            _suppressSwitchWrite = false;

            _enabledIds = _steamPathService.GetFamilyShareAppIds().ToHashSet();

            // 过滤要靠 Steam 客户端接口判断有没有该游戏的访问权，
            // 没连上时这个判断恒为假，整份列表都会被当成未拥有而丢掉。
            // 连接失败的文案已经按原因分好了：没开客户端、开了没登录、
            // 还在启动中，各说各的，直接拿来当界面提示。
            if (!_achievementService.IsConnected && !_achievementService.Connect())
            {
                var error = _achievementService.LastError ?? L.Get("Ach_ConnectFail");
                SetEmptyHintText(error);
                LogService.Error(L.Get("Family_LogCategory"), error);
                return;
            }

            var candidates = await _achievementService.ParseOwnedGamesAsync();
            if (_disposed) return;

            var games = _achievementService.FilterSubscribed(candidates);
            _allGames = games;

            if (games.Count == 0) SetEmptyHint("Family_SteamNoGame");

            ApplyFilter();
            // 两个数字分开记：候选数来自 appinfo，过滤后才是真正有访问权的，
            // 只报最终结果的话分不清是清单为空还是判定全被否掉
            LogService.Info(L.Get("Family_LogCategory"),
                $"{L.Get("Family_LogLoaded", _allGames.Count, _enabledIds.Count)}" +
                $"（候选 {candidates.Count}，过滤后 {games.Count}）");
        }
        catch (Exception ex)
        {
            LogService.Error(L.Get("Family_LogCategory"), L.Get("Family_LoadFailed", ex.Message));
        }
        finally
        {
            _suppressSwitchWrite = false;
            _isLoading = false;
        }
    }

    [RelayCommand]
    private void Enable(AchievementGameInfo? game) => Toggle(game, true);

    [RelayCommand]
    private void Disable(AchievementGameInfo? game) => Toggle(game, false);

    private void Toggle(AchievementGameInfo? game, bool enable)
    {
        if (game == null) return;

        var changed = enable
            ? _enabledIds.Add(game.AppId)
            : _enabledIds.Remove(game.AppId);
        if (!changed) return;

        if (!_steamPathService.SetFamilyShareAppIds(_enabledIds.OrderBy(id => id).ToList()))
        {
            // 落盘失败要把内存里的名单退回去，否则界面和文件会不一致
            if (enable) _enabledIds.Remove(game.AppId);
            else _enabledIds.Add(game.AppId);
            LogService.Error(L.Get("Family_LogCategory"), L.Get("Family_WriteFailed"));
            return;
        }

        LogService.Info(L.Get("Family_LogCategory"),
            L.Get(enable ? "Family_LogAppIdAdded" : "Family_LogAppIdRemoved", game.AppId));

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var keyword = SearchText?.Trim() ?? string.Empty;
        bool Match(AchievementGameInfo g) =>
            keyword.Length == 0 ||
            g.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            g.AppId.ToString().Contains(keyword, StringComparison.Ordinal);

        // 排序同时作用于两栏：同一套比较规则，各自排各自的集合
        IEnumerable<AchievementGameInfo> ordered = SelectedSortOption switch
        {
            "NameDesc" => _allGames.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase),
            "AppIdAsc" => _allGames.OrderBy(g => g.AppId),
            "AppIdDesc" => _allGames.OrderByDescending(g => g.AppId),
            _ => _allGames.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
        };

        _enabledFiltered.Clear();
        _disabledFiltered.Clear();

        foreach (var game in ordered)
        {
            if (!Match(game)) continue;
            if (_enabledIds.Contains(game.AppId)) _enabledFiltered.Add(game);
            else _disabledFiltered.Add(game);
        }

        EnabledGames.Clear();
        DisabledGames.Clear();
        _enabledVisible = 0;
        _disabledVisible = 0;

        HasEnabledGames = _enabledFiltered.Count > 0;
        HasDisabledGames = _disabledFiltered.Count > 0;
        EnabledCountText = L.Get("Family_CountText", _enabledFiltered.Count);
        DisabledCountText = L.Get("Family_CountText", _disabledFiltered.Count);

        FillFirstPage();
    }

    /// <summary>先只铺一页，剩下的等滚动靠近底部再追加。</summary>
    private void FillFirstPage()
    {
        AppendPage(EnabledGames, _enabledFiltered, ref _enabledVisible);
        AppendPage(DisabledGames, _disabledFiltered, ref _disabledVisible);
    }

    /// <summary>
    /// 滚动接近底部时补一页。两栏是切着看的，只推进当前那一栏，
    /// 另一栏等切过去滚动时再补。
    /// </summary>
    public Task LoadMoreAsync()
    {
        // 每次滚动都会走到这里，防一下重入，避免同一页被追加两遍
        if (_isLoadingMore) return Task.CompletedTask;

        // 只判当前这一栏还有没有剩余，另一栏的数据切过去时再补
        if (IsShowingEnabled
            ? _enabledVisible >= _enabledFiltered.Count
            : _disabledVisible >= _disabledFiltered.Count)
        {
            return Task.CompletedTask;
        }

        _isLoadingMore = true;
        try
        {
            if (IsShowingEnabled) AppendPage(EnabledGames, _enabledFiltered, ref _enabledVisible);
            else AppendPage(DisabledGames, _disabledFiltered, ref _disabledVisible);
        }
        finally
        {
            _isLoadingMore = false;
        }
        return Task.CompletedTask;
    }

    private void AppendPage(ObservableCollection<AchievementGameInfo> target,
                            List<AchievementGameInfo> source, ref int visible)
    {
        var end = Math.Min(visible + PageSize, source.Count);
        for (var i = visible; i < end; i++)
        {
            var game = source[i];
            // 封面地址要探本地缓存，逐条算代价不小，只给真正要显示的条目算
            if (string.IsNullOrEmpty(game.CoverUrl))
                game.CoverUrl = BuildCoverUrl(game);
            target.Add(game);
        }
        visible = end;
    }

    private void SetEmptyHint(string? key) => SetEmptyHintText(key == null ? null : L.Get(key));

    /// <summary>提示只在这一页的列表区显示，空列表时替用户说明原因。</summary>
    private void SetEmptyHintText(string? text)
    {
        EmptyHint = text ?? string.Empty;
        HasEmptyHint = !string.IsNullOrEmpty(EmptyHint);
    }

    private string BuildCoverUrl(AchievementGameInfo game)
    {
        var appId = (int)game.AppId;
        var parts = new List<string>();

        var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache", "covers", $"{appId}.jpg");
        if (File.Exists(local))
            parts.Add(new Uri(local).AbsoluteUri);

        parts.AddRange(_steamApiService.GetCoverUrls(appId));
        parts.Add($"storeapi://{appId}");

        return string.Join("|", parts);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
    }
}
