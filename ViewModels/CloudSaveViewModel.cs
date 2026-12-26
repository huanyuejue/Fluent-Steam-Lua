using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamLuaManager.Models;
using SteamLuaManager.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;

namespace SteamLuaManager.ViewModels;

public partial class CloudSaveViewModel : ObservableObject, IDisposable
{
    private bool _disposed;
    private readonly ICloudRedirectService _cloudService;
    private readonly ISteamPathService _steamPathService;
    private readonly ISettingsService _settingsService;
    private readonly IDialogService _dialogService;
    private readonly ISteamApiService _steamApiService;
    private readonly ILuaFileManager _luaFileManager;
    private readonly ISteam760CloudService _steam760Service;

    private bool _syncingCloudEnabled;
    private bool _listProgressSeen;
    // 进程内是否已比对过云存档 DLL：只在首次进页面做一次，避免每次导航都读文件
    private bool _dllCheckedThisSession;
    private readonly Dictionary<int, string> _saveDirs = new();

    public ObservableCollection<GameInfo> RedirectedGames { get; } = new();

    // 选项列表永不重建：显示名每次按当前语言计算，切语言只通知刷新文本
    public sealed class SortOptionItem : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly string _displayKey;
        public string Code { get; }

        public SortOptionItem(string displayKey, string code)
        {
            _displayKey = displayKey;
            Code = code;
        }

        public string Display => L.Get(_displayKey);

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public void RefreshDisplay() =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Display)));
    }

    public System.Collections.Generic.List<SortOptionItem> SortOptions { get; } = new()
    {
        new("Cloud_SortTimeDesc", "TimeDesc"),
        new("Cloud_SortTimeAsc", "TimeAsc"),
        new("Cloud_SortAppIdAsc", "AppIdAsc"),
        new("Cloud_SortAppIdDesc", "AppIdDesc"),
    };

    private string _sortCode = "TimeDesc";

    public SortOptionItem? SelectedSortOptionItem
    {
        get => SortOptions.FirstOrDefault(o => o.Code == _sortCode);
        set
        {
            if (value is null || value.Code == _sortCode) return;
            _sortCode = value.Code;
            ApplySorting();
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private bool _isCloudEnabled;

    [ObservableProperty]
    private bool _isBusy;

    private string _syncPathText = "";
    public string SyncPathText
    {
        get => string.IsNullOrEmpty(_syncPathText) ? L.Get("Cloud_NotConfigured") : _syncPathText;
        set => SetProperty(ref _syncPathText, value == L.Get("Cloud_NotConfigured") ? "" : value);
    }

    // 列表区状态行：闲置显示默认提示，连接/读取/删除中与失败时替换显示；
    // 本页所有操作反馈统一走这里，顶部不再保留任何输出
    [ObservableProperty]
    private string _listStatusText = L.Get("Cloud_IdleFolderHint");

    [ObservableProperty]
    private bool _isListHintVisible = true;

    // 已部署 DLL 落后于软件包内版本时置位：界面据此显示一条可点击的更新提示。
    // 由启用流程覆盖写入，所以不阻断开关，只做告知
    [ObservableProperty]
    private bool _isCloudDllOutdated;

    [ObservableProperty]
    private string _cloudDllOutdatedText = "";

    // VC++ 运行库检查结果：检测本身只在进程内做一次（缓存在 VcRuntimeChecker），
    // 这里记下本次结果供文案刷新；缺失时在页面顶部显示黄色提示并给出微软官方下载按钮
    private VcRuntimeChecker.VcRuntimeInfo? _vcRuntimeInfo;

    [ObservableProperty]
    private bool _isVcRuntimeMissing;

    [ObservableProperty]
    private string _vcRuntimeStatusText = "";

    // 已安装时拼在顶部「注意」那句后面（带分隔符），缺失时为空，由黄色提示条说明
    public string VcRuntimeDescSuffix => _vcRuntimeInfo?.Installed == true
        ? " · " + VcRuntimeStatusText
        : "";

    // 页面底部通用提示：操作结果统一走这里，3 秒后自动消失（与其他页面一致）
    [ObservableProperty]
    private string _statusMessage = "";

    private System.Windows.Threading.DispatcherTimer? _statusTimer;

    partial void OnStatusMessageChanged(string value)
    {
        _statusTimer?.Stop();
        if (string.IsNullOrEmpty(value)) return;
        _statusTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        StatusMessage = string.Empty;
    }

    public CloudSaveViewModel(
        ICloudRedirectService cloudService,
        ISteamPathService steamPathService,
        ISettingsService settingsService,
        IDialogService dialogService,
        ISteamApiService steamApiService,
        ILuaFileManager luaFileManager,
        ISteam760CloudService steam760Service)
    {
        _cloudService = cloudService;
        _steamPathService = steamPathService;
        _settingsService = settingsService;
        _dialogService = dialogService;
        _steamApiService = steamApiService;
        _luaFileManager = luaFileManager;
        _steam760Service = steam760Service;
        // 存储服务选项列表只构建一次，切语言靠刷新显示名而非重建列表
        CloudProviders = _cloudService.ProviderOptions.Select(o => new ProviderChoice(o)).ToList();
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalizationService.CurrentLanguage) || _disposed) return;
        // 选项列表保持同一实例，只刷新显示名；列表不重建，选择器选中项不受影响
        foreach (var o in SortOptions) o.RefreshDisplay();
        foreach (var o in CloudProviders) o.RefreshDisplay();
        foreach (var a in WebDavAuthOptions) a.RefreshDisplay();
        OnPropertyChanged(nameof(SyncPathText));
        RefreshProviderStatus();
        SetIdleListHint();
        RefreshCloudDllState();
        if (_vcRuntimeInfo != null) RefreshVcRuntimeText();
        if (SelectedProvider == "steam760")
            _ = RefreshSteam760QuotaAsync(CancellationToken.None);
        foreach (var g in RedirectedGames) g.RefreshLocalizedTexts();
        var games = RedirectedGames.ToList();
        _steamApiService.PopulateFromCache(games);
        _ = RefreshMissingInfoAsync(games);
    }

    public void OnNavigatedTo()
    {
        EnsureVcRuntimeChecked();
        _ = RefreshAsync();
    }

    // VC++ 运行库只在进程内首次进页面时检查一次（读注册表很快，同步做即可）；
    // 重进页面只沿用结果，语言切换也只重算文案
    private void EnsureVcRuntimeChecked()
    {
        _vcRuntimeInfo ??= VcRuntimeChecker.CheckOnce();
        RefreshVcRuntimeText();
    }

    private void RefreshVcRuntimeText()
    {
        var installed = _vcRuntimeInfo?.Installed == true;
        IsVcRuntimeMissing = !installed;
        VcRuntimeStatusText = installed
            ? L.Get("Cloud_VcRuntimeInstalled", _vcRuntimeInfo!.Version.TrimStart('v', 'V'))
            : L.Get("Cloud_VcRuntimeMissing", VcRuntimeChecker.MinimumVersion);
        OnPropertyChanged(nameof(VcRuntimeDescSuffix));
    }

    // 一键去微软官方下载 Microsoft Visual C++ 2015-2022 Redistributable (x64)
    [RelayCommand]
    private void InstallVcRuntime()
    {
        try
        {
            Process.Start(new ProcessStartInfo(VcRuntimeChecker.DownloadUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = L.Get("Cloud_VcRuntimeOpenFailed", ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogVcRuntimeOpenFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        // 云端名单是 N+1 远端请求，设总超时兜底，避免无限挂起
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_refreshCts.Token, timeout.Token);
        try
        {
            IsBusy = true;
            await RefreshCoreAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            // 被新切换中断静默让路；超时才在列表区提示
            if (timeout.IsCancellationRequested)
            {
                IsListHintVisible = true;
                ListStatusText = L.Get("Cloud_ReadTimeout");
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogRefreshTimeout"));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 内部调用走这里：调用方已持有 IsBusy，不再经过入口守卫
    private async Task RefreshCoreAsync(CancellationToken ct = default)
    {
        try
        {
            var st = await _cloudService.RefreshStatusAsync();
            _syncingCloudEnabled = true;
            try { IsCloudEnabled = st.CloudEnabled; }
            finally { _syncingCloudEnabled = false; }
            SyncPathText = st.SyncPath ?? "";
            RefreshProviderBlock();
            SetIdleListHint();
            RefreshProviderStatus();
            // 进程内只在首次进页面比一次：DLL 不会在运行期间自己变，反复读写没意义；
            // 手动更新与切语言另有入口刷新，不依赖这里
            if (!_dllCheckedThisSession)
            {
                _dllCheckedThisSession = true;
                RefreshCloudDllState();
            }

            // 云端源未登录/无凭证时不发起连接，直接显示闲置提示，避免空等超时
            if (SelectedProvider != "folder" && !IsProviderSignedIn)
            {
                _saveDirs.Clear();
                RedirectedGames.Clear();
                if (SelectedProvider == "steam760")
                {
                    ListStatusText = L.Get("Cloud_Steam760_NoSteam");
                    IsListHintVisible = true;
                    HasSteam760Quota = false;
                    Steam760QuotaFraction = 0;
                    Steam760QuotaText = L.Get("Cloud_Steam760_NoSteam");
                }
                else
                {
                    SetIdleListHint();
                }
                return;
            }

            // Steam 没启动时这里直接给出可操作提示，不去等 worker 超时，也不把
            // steam_pipe_unavailable 这种内部错误码丢给用户。
            if (SelectedProvider == "steam760" && !SteamProcess.IsSteamRunning())
            {
                _saveDirs.Clear();
                RedirectedGames.Clear();
                HasSteam760Quota = false;
                Steam760QuotaFraction = 0;
                Steam760QuotaText = L.Get("Cloud_Steam760_SteamNotRunning");
                ListStatusText = L.Get("Cloud_Steam760_SteamNotRunning");
                IsListHintVisible = true;
                return;
            }

            if (SelectedProvider == "steam760")
                await RefreshSteam760QuotaAsync(ct);

            // 名单与封面沿用主页逻辑：先用 Lua 名单与本地缓存秒填，缺的再走网络补齐；
            // 连接与读取进度直接显示在列表区
            var progress = new Progress<string>(msg =>
            {
                _listProgressSeen = true;
                ListStatusText = msg;
                IsListHintVisible = true;
            });
            List<RedirectedApp> scanned;
            try
            {
                if (SelectedProvider == "folder")
                {
                    scanned = await _cloudService.GetRedirectedAppsAsync(progress, ct);
                }
                else
                {
                    // 连接看门狗：25 秒内无任何进度回报视为连接阶段卡死（DNS/代理黑洞），
                    // 有进度则放行到 90 秒总预算；本地目录扫描快，不走看门狗
                    _listProgressSeen = false;
                    ListStatusText = L.Get("Cloud_Connecting");
                    IsListHintVisible = true;
                    var listTask = _cloudService.GetRedirectedAppsAsync(progress, ct);
                    var winner = await Task.WhenAny(listTask, Task.Delay(TimeSpan.FromSeconds(25), ct));
                    if (winner != listTask && !_listProgressSeen)
                    {
                        ct.ThrowIfCancellationRequested();
                        _refreshCts?.Cancel();
                        throw new TimeoutException(L.Get("Cloud_ConnectTimeout"));
                    }
                    scanned = await listTask;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 名单失败清空旧源残留，错误直接显示在列表区
                _saveDirs.Clear();
                RedirectedGames.Clear();
                IsListHintVisible = true;
                ListStatusText = ex is TimeoutException ? ex.Message : L.Get("Cloud_RefreshListFailed", ex.Message);
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogRefreshListFailed", ex.Message));
                return;
            }
            var luaById = new Dictionary<int, GameInfo>();
            try
            {
                foreach (var g in await _luaFileManager.ScanLuaFilesAsync())
                    luaById[g.AppId] = g;
            }
            catch (Exception ex)
            {
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_ReadLuaFailed", ex.Message));
            }
            _saveDirs.Clear();
            var list = new List<GameInfo>();
            foreach (var s in scanned)
            {
                _saveDirs[s.AppId] = s.SaveDir;
                GameInfo g;
                if (luaById.TryGetValue(s.AppId, out var lg))
                    g = lg;
                else
                    g = new GameInfo { AppId = s.AppId, GameName = $"AppID: {s.AppId}" };
                g.LastSaveTime = s.LastSaveTime;
                list.Add(g);
            }
            _steamApiService.PopulateFromCache(list);
            RedirectedGames.Clear();
            foreach (var g in list)
                RedirectedGames.Add(g);
            ApplySorting();
            // 有名单隐藏提示行；云端源空名单单独提示（远端还没有 CloudRedirect 目录），
            // 避免被误读成“连接失败”或“本地源没存档”；有跳过项则常驻显示失败说明
            var listFails = _cloudService.GetLastListFailures();
            if (RedirectedGames.Count == 0 && SelectedProvider != "folder" && listFails.Count == 0)
            {
                ListStatusText = L.Get("Cloud_CloudListEmpty");
                IsListHintVisible = true;
                LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogCloudListEmpty"));
            }
            else if (listFails.Count > 0)
            {
                var shown = listFails.Count <= 3
                    ? string.Join("，", listFails)
                    : string.Join("，", listFails.Take(3)) + L.Get("Cloud_EtAl", listFails.Count);
                ListStatusText = RedirectedGames.Count == 0
                    ? L.Get("Cloud_SkippedEmpty", listFails.Count, shown)
                    : L.Get("Cloud_SkippedPartial", shown, RedirectedGames.Count);
                IsListHintVisible = true;
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogSkipped", listFails.Count, string.Join("；", listFails)));
            }
            else
            {
                RestoreIdleListHint();
            }
            RefreshProviderStatus();
            _ = RefreshMissingInfoAsync(list);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            IsListHintVisible = true;
            ListStatusText = L.Get("Cloud_RefreshFailed", ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogRefreshFailed2", ex.Message));
        }
    }

    // 列表区闲置提示：未配置时显示，连接/读取中与失败时被替换
    private void SetIdleListHint()
    {
        ListStatusText = SelectedProvider switch
        {
            "folder" => L.Get("Cloud_IdleFolderHint"),
            "steam760" => L.Get("Cloud_Steam760_EmptyHint"),
            _ => L.Get("Cloud_IdleCloudHint"),
        };
        IsListHintVisible = true;
    }

    // 本页所有操作反馈统一走列表状态区，顶部不再保留任何输出
    private void SetListStatus(string message)
    {
        ListStatusText = message;
        IsListHintVisible = true;
    }

    // 名单排序：默认存档时间倒序（无时间沉底），切换只重排不重拉
    private void ApplySorting()
    {
        if (RedirectedGames.Count == 0) return;
        var sorted = _sortCode switch
        {
            "TimeAsc" => RedirectedGames
                .OrderBy(g => g.LastSaveTime ?? DateTime.MaxValue)
                .ThenBy(g => g.AppId).ToList(),
            "AppIdAsc" => RedirectedGames.OrderBy(g => g.AppId).ToList(),
            "AppIdDesc" => RedirectedGames.OrderByDescending(g => g.AppId).ToList(),
            _ => RedirectedGames
                .OrderByDescending(g => g.LastSaveTime ?? DateTime.MinValue)
                .ThenBy(g => g.AppId).ToList(),
        };
        RedirectedGames.Clear();
        foreach (var g in sorted)
            RedirectedGames.Add(g);
    }

    // 后台补齐缺失的名称与封面，失败静默（本地已有内容不受影响）
    private CancellationTokenSource? _infoCts;
    private async Task RefreshMissingInfoAsync(List<GameInfo> games)
    {
        try { _infoCts?.Cancel(); } catch { }
        if (_disposed) return;
        var cts = new CancellationTokenSource();
        _infoCts = cts;
        var language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            await _steamApiService.RefreshGameInfoAsync(games, cts.Token);
            // 后台补到的名字可能改变按名排序，收尾重排一次
            if (!_disposed && !cts.IsCancellationRequested && language == LocalizationService.Instance.CurrentLanguage)
                ApplySorting();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_InfoFillFailed", ex.Message));
        }
        finally
        {
            if (ReferenceEquals(_infoCts, cts)) _infoCts = null;
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void OpenSaveFolder(int appId)
    {
        try
        {
            // Steam 760 云端没有网页控制台；打开这个游戏的 760 文件详情窗口，
            // 把外层列表里的 GameInfo 传进去，详情页和外面的卡片长得一样
            if (_cloudService.GetCloudProvider() == "steam760")
            {
                var game = RedirectedGames.FirstOrDefault(g => g.AppId == appId)
                           ?? new GameInfo { AppId = appId, GameName = $"AppID: {appId}" };
                if (string.IsNullOrWhiteSpace(game.GameName)) game.GameName = $"AppID: {appId}";
                var win = new Views.Steam760ManagerWindow(_steam760Service, game);
                win.Owner = System.Windows.Application.Current.MainWindow;
                win.ShowDialog();
                _ = RefreshAsync();
                return;
            }
            // 云端源无本地目录，打开对应网页控制台
            if (_cloudService.GetCloudProvider() != "folder")
            {
                var url = _cloudService.GetCloudConsoleUrl(appId);
                if (string.IsNullOrEmpty(url))
                {
                    SetListStatus(L.Get("Cloud_CantLocateCloud"));
                    return;
                }
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                return;
            }
            if (!_saveDirs.TryGetValue(appId, out var dir) || !Directory.Exists(dir))
            {
                SetListStatus(L.Get("Cloud_NoSaveDir"));
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetListStatus(L.Get("Cloud_OpenSaveFailed"));
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogOpenSaveFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task DeleteGameAsync(GameInfo? game)
    {
        if (IsBusy || game == null) return;
        var isCloud = _cloudService.GetCloudProvider() != "folder";
        // Steam 760 的读删都要靠运行中的 Steam 会话；其它源删除前需要先退出 Steam
        if (_cloudService.GetCloudProvider() != "steam760" && SteamProcess.IsSteamRunning())
        {
            SetListStatus(L.Get("Cloud_ExitSteamFirst"));
            await _dialogService.ShowAlertAsync(L.Get("Cloud_SteamRunningDeleteTitle"),
                L.Get("Cloud_SteamRunningDeleteBody"));
            return;
        }

        // 提供商在 preview 前捕获：确认文案、删除语义、完成提示与本次 preview 口径一致
        DeletePreview preview;
        try
        {
            var previewProgress = new Progress<string>(msg => SetListStatus(msg));
            preview = await Task.Run(() => _cloudService.PreviewAppDeleteAsync(game.AppId, previewProgress));
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogPreviewFailed", ex.Message));
            return;
        }
        if (preview.Targets.Count == 0)
        {
            SetListStatus(L.Get("Cloud_NoDeletable"));
            return;
        }

        var displayName = string.IsNullOrEmpty(game.GameName) ? game.AppId.ToString() : game.GameName;
        var confirmNote = isCloud
            ? L.Get("Cloud_CloudDeleteNote")
            : null;
        if (!await _dialogService.ShowDeleteSavesConfirmAsync(displayName, game.AppId, preview.Targets, preview.BackupDir, confirmNote))
        {
            RestoreIdleListHint();
            return;
        }

        try
        {
            IsBusy = true;
            var progress = new Progress<string>(msg => SetListStatus(msg));
            await _cloudService.DeleteAppSavesAsync(preview, progress);
            // 删除后报告本地残留：云端已清，但游戏目录里的存档还在，Steam 下次启动会重新上传。
            // 只读扫描，不删本地任何文件。
            var remnants = isCloud ? await Task.Run(() => _cloudService.FindLocalRemnants(game.AppId)) : null;
            await RefreshCoreAsync();
            var body = isCloud
                ? L.Get("Cloud_DeletedCloudBody", displayName, preview.BackupDir)
                : L.Get("Cloud_DeletedLocalBody", displayName, preview.BackupDir);
            if (remnants is { Count: > 0 })
            {
                var sample = string.Join("\n", remnants.Take(3).Select(r => "  " + r.FileName));
                var more = remnants.Count > 3 ? L.Get("Cloud_EtAl", remnants.Count) : "";
                body += "\n\n" + L.Get("Cloud_LocalRemnantBody", remnants.Count, sample, more);
            }
            await _dialogService.ShowAlertAsync(L.Get("Cloud_DeletedTitle"), body);
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDeleteFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnIsCloudEnabledChanged(bool value)
    {
        if (_syncingCloudEnabled) return;
        _ = ApplyCloudEnabledAsync(value);
    }

    private void RevertToggle(bool value)
    {
        _syncingCloudEnabled = true;
        try { IsCloudEnabled = value; }
        finally { _syncingCloudEnabled = false; }
    }

    private async Task ApplyCloudEnabledAsync(bool value)
    {
        if (IsBusy)
        {
            RevertToggle(!value);
            return;
        }
        try
        {
            IsBusy = true;
            if (value)
            {
                var settings = _settingsService.Load();
                if (!settings.CloudBackupConfirmed)
                {
                    // 三合一：备份确认 + 启用 + 重启选项一次问完，不勾备份不让启用；
                    // 确认标记只在启用成功后落盘，启用失败下次重问
                    var (confirmed, restartNow) = await _dialogService.ShowEnableCloudConfirmAsync();
                    if (!confirmed)
                    {
                        RevertToggle(false);
                        return;
                    }
                    var progress = new Progress<string>(msg => SetListStatus(msg));
                    await _cloudService.EnableAsync(null, progress);
                    settings.CloudBackupConfirmed = true;
                    _settingsService.Save(settings);
                    if (restartNow)
                    {
                        var result = SteamProcess.RestartSteam(_steamPathService);
                        if (!result.Ok)
                        {
                            SetListStatus(result.Message);
                            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogRestartFailed", result.Message));
                        }
                    }
                    else
                    {
                        SetListStatus(L.Get("Cloud_EnabledNoRestart"));
                    }
                }
                else
                {
                    var progress = new Progress<string>(msg => SetListStatus(msg));
                    await _cloudService.EnableAsync(null, progress);
                    await PromptRestartSteamAsync(L.Get("Cloud_EnabledShort"));
                }
            }
            else
            {
                await _cloudService.DisableAsync();
                await PromptRestartSteamAsync(L.Get("Cloud_DisabledShort"));
            }
            await RefreshCoreAsync();
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogToggleFailed", ex.Message));
            RevertToggle(!value);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 重启二选一：立即重启走共用逻辑，暂不重启保留现状
    private async Task PromptRestartSteamAsync(string doneMessage)
    {
        var restart = await _dialogService.ShowConfirmAsync(
            L.Get("Cloud_RestartTitle"),
            L.Get("Cloud_RestartBody", doneMessage),
            L.Get("Cloud_RestartNow"), L.Get("Cloud_RestartLater"));
        if (!restart) return;
        var result = SteamProcess.RestartSteam(_steamPathService);
        if (!result.Ok)
        {
            SetListStatus(result.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogRestartFailed", result.Message));
        }
    }

    [RelayCommand]
    private async Task BrowseSyncPathAsync()
    {
        if (IsBusy) return;
        string? dir;
        try
        {
            var mainWindow = System.Windows.Application.Current?.MainWindow;
            var owner = mainWindow == null
                ? IntPtr.Zero
                : new System.Windows.Interop.WindowInteropHelper(mainWindow).Handle;
            dir = FolderPicker.PickFolder(
                string.IsNullOrEmpty(_syncPathText) ? null : _syncPathText, owner);
        }
        catch (Exception ex)
        {
            SetListStatus(L.Get("Cloud_BrowseFailed"));
            LogService.Error(L.Get("LogCat_Cloud"), L.Get("Cloud_LogBrowseFailed", ex));
            return;
        }
        if (string.IsNullOrEmpty(dir)) return;
        await ApplyNewSyncPathAsync(dir);
    }

    [RelayCommand]
    private async Task ResetSyncPathAsync()
    {
        var def = _cloudService.GetDefaultSyncPath();
        if (string.IsNullOrEmpty(def))
        {
            SetListStatus(L.Get("Cloud_NoSteamPath"));
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogResetDirFailed"));
            return;
        }
        await ApplyNewSyncPathAsync(def);
    }

    // ========== 云端提供商（与上游 companion 同契约，唯一真相在 config.json） ==========

    // 存储服务选项：显示名按当前语言实时取值（本地/s3 需本地化，品牌名恒定）
    public sealed class ProviderChoice : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly CloudProviderOption _option;

        public ProviderChoice(CloudProviderOption option) => _option = option;

        public string Id => _option.Id;

        public string DisplayName => _option.DisplayKey is { } key ? L.Get(key) : _option.DisplayName;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public void RefreshDisplay() =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(DisplayName)));
    }

    public System.Collections.Generic.List<ProviderChoice> CloudProviders { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedProviderOption))]
    private string _selectedProvider = "folder";

    public ProviderChoice? SelectedProviderOption
    {
        get => CloudProviders.FirstOrDefault(o => o.Id == SelectedProvider);
        set { if (value != null) SelectedProvider = value.Id; }
    }

    [ObservableProperty]
    private bool _isCloudProvider;

    [ObservableProperty]
    private string _providerStatusLine = "";

    // 远端根目录单独一行展示，不再拼在登录状态后面
    [ObservableProperty]
    private string _remoteRootLine = "";

    // Steam 760 云端容量（整个 AppID 760 的配额，含截图等全部文件）
    [ObservableProperty]
    private string _steam760QuotaText = "";

    [ObservableProperty]
    private double _steam760QuotaFraction;

    [ObservableProperty]
    private bool _hasSteam760Quota;

    private string _remoteRootPart = "";
    private string _authStatusPart = "";

    [ObservableProperty]
    private bool _isProviderSignedIn;

    [ObservableProperty]
    private bool _isSigningIn;

    public System.Collections.ObjectModel.ObservableCollection<string> AuthLogLines { get; } = new();

    // R2 表单
    [ObservableProperty] private string _r2AccountId = "";
    [ObservableProperty] private string _r2AccessKeyId = "";
    [ObservableProperty] private string _r2SecretKey = "";
    [ObservableProperty] private string _r2Bucket = "";
    [ObservableProperty] private string _r2KeyPrefix = "";
    [ObservableProperty] private string _r2Endpoint = "";

    // S3 表单
    [ObservableProperty] private string _s3AccessKeyId = "";
    [ObservableProperty] private string _s3SecretKey = "";
    [ObservableProperty] private string _s3Bucket = "";
    [ObservableProperty] private string _s3Endpoint = "";
    [ObservableProperty] private string _s3Region = "";
    [ObservableProperty] private string _s3KeyPrefix = "";
    [ObservableProperty] private string _s3CaCertPath = "";
    [ObservableProperty] private bool _s3SignPayload;
    [ObservableProperty] private bool _s3AllowInsecureHttp;
    [ObservableProperty] private bool _s3AllowInsecureTls;

    // WebDAV 表单
    [ObservableProperty] private string _webDavUrl = "";
    [ObservableProperty] private string _webDavUsername = "";
    [ObservableProperty] private string _webDavPassword = "";
    [ObservableProperty] private string _webDavBearerToken = "";
    [ObservableProperty] private string _webDavKeyPrefix = "";
    [ObservableProperty] private string _webDavTimeout = "0";
    [ObservableProperty] private string _webDavExtraHeaders = "";
    [ObservableProperty] private bool _webDavAllowInsecureHttp;
    [ObservableProperty] private bool _webDavAllowInsecureTls;

    // 三个云存储配置卡片默认展开；折叠状态只作用于当前界面，不写入配置文件。
    [ObservableProperty] private bool _isR2ConfigExpanded = true;
    [ObservableProperty] private bool _isS3ConfigExpanded = true;
    [ObservableProperty] private bool _isWebDavConfigExpanded = true;

    public sealed class WebDavAuthChoice : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly string _displayKey;
        public string Id { get; }

        public WebDavAuthChoice(string id, string displayKey)
        {
            Id = id;
            _displayKey = displayKey;
        }

        public string Display => L.Get(_displayKey);

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public void RefreshDisplay() =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Display)));
    }

    public System.Collections.Generic.List<WebDavAuthChoice> WebDavAuthOptions { get; } = new()
    {
        new("basic", "Cloud_WebDavAuthBasic"),
        new("auto", "Cloud_WebDavAuthAuto"),
        new("digest", "Cloud_WebDavAuthDigest"),
        new("ntlm", "Cloud_WebDavAuthNtlm"),
        new("negotiate", "Cloud_WebDavAuthNegotiate"),
        new("bearer", "Cloud_WebDavAuthBearer"),
        new("none", "Cloud_WebDavAuthNone"),
    };

    private string _webDavAuth = "basic";

    public WebDavAuthChoice? SelectedWebDavAuth
    {
        get => WebDavAuthOptions.FirstOrDefault(o => o.Id == _webDavAuth);
        set
        {
            if (value == null || value.Id == _webDavAuth) return;
            _webDavAuth = value.Id;
            OnPropertyChanged();
        }
    }

    private bool _syncingProvider;
    private CancellationTokenSource? _signInCts;
    private CancellationTokenSource? _refreshCts;
    private int _authLogGeneration;

    partial void OnSelectedProviderChanged(string value)
    {
        if (_syncingProvider) return;
        IsCloudProvider = value != "folder";
        try
        {
            _cloudService.SetCloudProvider(value);
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_ProviderSwitchedLog", ProviderDisplayName(value)));
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogProviderSwitchFailed", ex.Message));
            RefreshProviderStatus();
            return;
        }
        RefreshProviderStatus();
        // 切源即切名单：中断进行中的刷新，以新源为准重拉
        _ = RefreshAfterProviderSwitchAsync();
        // DLL 启动时读配置，切源必须重启 Steam 才生效；连点切换只弹一次
        _pendingRestartProviderName = value;
        _ = PromptRestartAfterSwitchAsync();
    }

    private bool _restartPromptShowing;
    private string _pendingRestartProviderName = string.Empty;

    private async Task PromptRestartAfterSwitchAsync()
    {
        if (_restartPromptShowing) return;
        _restartPromptShowing = true;
        try
        {
            // 连点切换只弹一次，弹窗时用最后一次切换的源名，避免新旧对不上
            await PromptRestartSteamAsync(L.Get("Cloud_ProviderSwitched", ProviderDisplayName(_pendingRestartProviderName)));
        }
        finally { _restartPromptShowing = false; }
    }

    // 等待进行中的刷新让路，避免 IsBusy 守卫吞掉本次切换；5 秒等不到则放弃，用户可手动刷新
    private async Task RefreshAfterProviderSwitchAsync()
    {
        _refreshCts?.Cancel();
        for (var i = 0; i < 50 && IsBusy; i++)
            await Task.Delay(100);
        if (IsBusy)
        {
            SetListStatus(L.Get("Cloud_SwitchQueued"));
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogSwitchWaitTimeout"));
            return;
        }
        await RefreshAsync();
    }

    private string ProviderDisplayName(string id) =>
        CloudProviders.FirstOrDefault(p => p.Id == id)?.DisplayName ?? id;

    // 切源/刷新后重读：下拉回显 + 状态行 + 有效根目录 + R2/S3 表单预填（secret 为空则不覆盖界面输入）
    private void RefreshProviderBlock()
    {
        _syncingProvider = true;
        try { SelectedProvider = _cloudService.GetCloudProvider(); }
        finally { _syncingProvider = false; }
        IsCloudProvider = SelectedProvider != "folder";
        RefreshEffectiveRoot();
        PrefillCredentialForms();
    }

    // 有效远端根目录：两台机器核对前缀是否一致就看这里；登录态追加在前面，
    // 未登录时根目录为空，只显示登录态
    private void RefreshEffectiveRoot()
    {
        try
        {
            var root = _cloudService.GetEffectiveRemoteRoot();
            _remoteRootPart = string.IsNullOrEmpty(root) ? "" : L.Get("Cloud_RemoteRoot", root);
        }
        catch
        {
            _remoteRootPart = "";
        }
        UpdateProviderStatusLine();
    }

    private void UpdateProviderStatusLine()
    {
        ProviderStatusLine = _authStatusPart;
        RemoteRootLine = _remoteRootPart;
    }

    // 容量是 760 的整个云空间（含截图等），和 FSL 自己列表里只算 fsl/ 文件不同；
    // 读取失败只影响这一小块，不打断存档名单与其它功能。
    private async Task RefreshSteam760QuotaAsync(CancellationToken ct)
    {
        HasSteam760Quota = false;
        Steam760QuotaText = L.Get("Cloud_Steam760_QuotaLoading");
        Steam760QuotaFraction = 0;
        try
        {
            var quota = await _steam760Service.GetQuotaAsync(ct);
            var percent = quota.MaxBytes > 0 ? quota.UsedBytes * 100.0 / quota.MaxBytes : 0;
            Steam760QuotaText = L.Get("Cloud_Steam760_QuotaSummary",
                FormatSteam760Bytes(quota.UsedBytes), FormatSteam760Bytes(quota.MaxBytes),
                percent.ToString("0.#"), quota.UsedFiles, quota.MaxFiles);
            Steam760QuotaFraction = quota.MaxBytes > 0 ? Math.Clamp((double)quota.UsedBytes / quota.MaxBytes, 0, 1) : 0;
            HasSteam760Quota = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Steam760QuotaText = L.Get("Cloud_Steam760_QuotaFailed", ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_Steam760_QuotaFailed", ex.Message));
        }
    }

    // 容量按 Steam 配额的十进制单位显示，20 GB 就是 20 GB，不按 2 的幂换算
    private static string FormatSteam760Bytes(long bytes)
    {
        if (bytes < 1000) return $"{bytes} B";
        if (bytes < 1_000_000) return $"{bytes / 1000.0:0.#} KB";
        if (bytes < 1_000_000_000) return $"{bytes / 1_000_000.0:0.##} MB";
        return $"{bytes / 1_000_000_000.0:0.##} GB";
    }

    // 比对已部署 DLL 与包内版本，决定是否显示更新提示。
    // 读 1.7MB 文件并算哈希有开销，调用点按需收敛：首次进页面一次、切语言、手动更新后
    private void RefreshCloudDllState()
    {
        try
        {
            var check = _cloudService.CheckDeployedDll();
            // 未部署不算"过旧"：首次开启时本来就会部署，提前提示只会让人困惑
            var outdated = check.State == CloudDllState.Outdated;
            IsCloudDllOutdated = outdated;
            CloudDllOutdatedText = outdated ? L.Get("Cloud_DllOutdated", check.BundledVersion) : "";
        }
        catch (Exception ex)
        {
            IsCloudDllOutdated = false;
            CloudDllOutdatedText = "";
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllCheckFailed", ex.Message));
        }
    }

    // 点提示立即部署：走与开启开关相同的部署路径（含占用探测与原子覆盖），
    // 不动开关本身，避免用户只想更新文件却被顺手打开了重定向
    [RelayCommand]
    private async Task UpdateCloudDllAsync()
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            StatusMessage = L.Get("Cloud_DeployingDll");
            await Task.Run(() => _cloudService.DeployDllOnly());
            RefreshCloudDllState();
            // 部署后回读一次状态才算成功：覆盖被占用时这里仍会是 Outdated
            StatusMessage = IsCloudDllOutdated
                ? L.Get("Cloud_DllUpdateFailed")
                : L.Get("Cloud_DllUpdated");
            if (IsCloudDllOutdated)
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateUnchanged"));
            else
                LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdated"));
        }
        catch (Exception ex)
        {
            // 部署失败的原因（文件被占用等）直接展示给用户，比笼统文案有指导意义
            StatusMessage = ex.Message;
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllDeployFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 登录态单独刷新：登录/保存凭证后只翻按钮状态，不覆盖操作结果提示
    private void UpdateSignedInFlag()
    {
        try
        {
            IsProviderSignedIn = SelectedProvider switch
            {
                "gdrive" or "onedrive" => _cloudService.CheckOAuthToken(SelectedProvider).Ok,
                "r2" => _cloudService.LoadR2Credentials() != null,
                "s3" => _cloudService.LoadS3Credentials() != null,
                "webdav" => _cloudService.LoadWebDavCredentials() != null,
                "steam760" => !string.IsNullOrWhiteSpace(_steamPathService.GetCustomPath()) || !string.IsNullOrWhiteSpace(_steamPathService.DetectSteamPath()),
                _ => false,
            };
        }
        catch (Exception ex)
        {
            IsProviderSignedIn = false;
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_SignedInReadFailed", ex.Message));
        }
    }

    // 登录态拼到远端根目录行；本地目录不显示，保持界面干净；
    // 登录态同步到 IsProviderSignedIn，供登录面板切换按钮
    private void RefreshProviderStatus()
    {
        try
        {
            UpdateSignedInFlag();
            switch (SelectedProvider)
            {
                case "gdrive" or "onedrive":
                    var (ok, msg) = _cloudService.CheckOAuthToken(SelectedProvider);
                    _authStatusPart = ok ? L.Get("Cloud_SignedIn", msg) : L.Get("Cloud_NotSignedIn", msg);
                    break;
                case "r2":
                case "s3":
                case "webdav":
                    var (_, credMsg) = _cloudService.CheckStoredCredentials(SelectedProvider);
                    _authStatusPart = credMsg;
                    break;
                case "steam760":
                    _authStatusPart = L.Get("Cloud_Steam760_Status");
                    break;
                default:
                    _authStatusPart = string.Empty;
                    break;
            }
        }
        catch (Exception ex)
        {
            IsProviderSignedIn = false;
            _authStatusPart = L.Get("Cloud_StatusReadFailed", ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogProviderStatusFailed", ex.Message));
        }
        UpdateProviderStatusLine();
    }

    private void PrefillCredentialForms()
    {
        try
        {
            var r2 = _cloudService.LoadR2Credentials();
            if (r2 != null)
            {
                R2AccountId = r2.AccountId;
                R2AccessKeyId = r2.AccessKeyId;
                R2Bucket = r2.Bucket;
                if (!string.IsNullOrEmpty(r2.KeyPrefix)) R2KeyPrefix = r2.KeyPrefix;
                if (!string.IsNullOrEmpty(r2.Endpoint)) R2Endpoint = r2.Endpoint;
                if (!string.IsNullOrEmpty(r2.SecretAccessKey)) R2SecretKey = r2.SecretAccessKey;
            }
            var s3 = _cloudService.LoadS3Credentials();
            if (s3 != null)
            {
                S3AccessKeyId = s3.AccessKeyId;
                S3Bucket = s3.Bucket;
                S3Endpoint = s3.Endpoint;
                S3Region = s3.Region;
                if (!string.IsNullOrEmpty(s3.KeyPrefix)) S3KeyPrefix = s3.KeyPrefix;
                if (!string.IsNullOrEmpty(s3.CaCertPath)) S3CaCertPath = s3.CaCertPath;
                S3SignPayload = s3.SignPayload;
                S3AllowInsecureHttp = s3.AllowInsecureHttp;
                S3AllowInsecureTls = s3.AllowInsecureTls;
                if (!string.IsNullOrEmpty(s3.SecretAccessKey)) S3SecretKey = s3.SecretAccessKey;
            }
            var webdav = _cloudService.LoadWebDavCredentials();
            if (webdav != null)
            {
                WebDavUrl = webdav.Url;
                WebDavUsername = webdav.Username;
                WebDavBearerToken = webdav.BearerToken;
                WebDavKeyPrefix = webdav.KeyPrefix;
                WebDavExtraHeaders = webdav.ExtraHeaders;
                WebDavTimeout = webdav.TimeoutSec.ToString();
                WebDavAllowInsecureHttp = webdav.AllowInsecureHttp;
                WebDavAllowInsecureTls = webdav.AllowInsecureTls;
                _webDavAuth = string.IsNullOrWhiteSpace(webdav.Auth)
                    ? "basic" : webdav.Auth.Trim().ToLowerInvariant();
                if (_webDavAuth is not ("basic" or "auto" or "digest" or "ntlm" or "negotiate" or "bearer" or "none"))
                    _webDavAuth = "basic";
                OnPropertyChanged(nameof(SelectedWebDavAuth));
                if (!string.IsNullOrEmpty(webdav.Password)) WebDavPassword = webdav.Password;
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogPrefillFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsSigningIn) return;
        if (SelectedProvider is not ("gdrive" or "onedrive")) return;
        IsSigningIn = true;
        _authLogGeneration++;
        AuthLogLines.Clear();
        _signInCts = new CancellationTokenSource();
        void Log(string msg) => System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            AuthLogLines.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            while (AuthLogLines.Count > 500)
                AuthLogLines.RemoveAt(0);
        });
        try
        {
            using var oauth = new CloudOAuthService();
            var tokenPath = _cloudService.GetTokenPath(SelectedProvider);
            var ok = await oauth.AuthorizeAsync(SelectedProvider, tokenPath, Log, _signInCts.Token);
            SetListStatus(ok ? L.Get("Cloud_LoginOkStatus") : L.Get("Cloud_LoginIncomplete"));
            if (ok) ScheduleAuthLogAutoClear();
            UpdateSignedInFlag();
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_OAuthResultLog", ok ? L.Get("Cloud_OAuthOk") : L.Get("Cloud_OAuthNo"), SelectedProvider));
        }
        catch (Exception ex)
        {
            SetListStatus(L.Get("Cloud_LoginError", ex.Message));
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogOAuthError", ex.Message));
        }
        finally
        {
            IsSigningIn = false;
            _signInCts?.Dispose();
            _signInCts = null;
        }
    }

    [RelayCommand]
    private void ClearAuthLog()
    {
        _authLogGeneration++;
        AuthLogLines.Clear();
    }

    // 登录成功后日志框 8 秒自动收起；期间重登/手动清空则取消本次自动清理
    private void ScheduleAuthLogAutoClear()
    {
        var gen = _authLogGeneration;
        _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ =>
        {
            if (gen == _authLogGeneration)
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => AuthLogLines.Clear());
        });
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        try { _signInCts?.Cancel(); } catch { }
    }

    // 列表区回到闲置：有名单隐藏提示行，空名单恢复闲置提示
    private void RestoreIdleListHint()
    {
        IsListHintVisible = RedirectedGames.Count == 0;
        if (IsListHintVisible) SetIdleListHint();
    }

    // 连接测试：只列举两级目录，不断 stats；0 数据不算错（提示核对前缀），鉴权/网络失败才报错
    // 结果由弹窗承载，不写顶部状态行；进行中与失败过程显示在列表状态区
    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsBusy || IsSigningIn) return;
        var provider = _cloudService.GetCloudProvider();
        if (provider == "folder")
        {
            ListStatusText = L.Get("Cloud_FolderModeNoTest");
            IsListHintVisible = true;
            return;
        }
        // 未登录直接指引去登录，不发 60 秒请求干等
        var signedIn = provider switch
        {
            "gdrive" or "onedrive" => _cloudService.CheckOAuthToken(provider).Ok,
            "r2" => _cloudService.LoadR2Credentials() != null,
            "s3" => _cloudService.LoadS3Credentials() != null,
            "webdav" => _cloudService.LoadWebDavCredentials() != null,
            "steam760" => !string.IsNullOrWhiteSpace(_steamPathService.GetCustomPath()) || !string.IsNullOrWhiteSpace(_steamPathService.DetectSteamPath()),
            _ => false,
        };
        if (!signedIn)
        {
            ListStatusText = provider == "steam760"
                ? L.Get("Cloud_Steam760_NoSteam")
                : L.Get("Cloud_NotLoggedInTest", ProviderDisplayName(provider));
            IsListHintVisible = true;
            return;
        }
        var display = ProviderDisplayName(provider);
        var root = _cloudService.GetEffectiveRemoteRoot();
        try
        {
            IsBusy = true;
            ListStatusText = L.Get("Cloud_Testing");
            IsListHintVisible = true;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var r = await _cloudService.TestCloudConnectionAsync(cts.Token);
            if (!string.IsNullOrEmpty(r.Error))
            {
                ListStatusText = L.Get("Cloud_TestFailedStatus", r.Error);
                IsListHintVisible = true;
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogTestFailed", provider, r.Error));
                await _dialogService.ShowAlertAsync(L.Get("Cloud_TestFailedTitle"),
                    L.Get("Cloud_TestFailedBody", display, root, r.Error));
                return;
            }
            // 空账号目录有多种成因（新配置 / 尚未存档 / 前缀配错），弹窗用完整说明避免误导；
            // 日志要一行一条便于翻查，另用简短版
            var detail = r.AccountCount == 0
                ? L.Get("Cloud_NoAccounts")
                : r.AppCount == 0
                    ? L.Get("Cloud_NoAppsUnderAccount", r.AccountCount)
                    : L.Get("Cloud_AccountsApps", r.AccountCount, r.AppCount);
            var logDetail = r.AccountCount == 0
                ? L.Get("Cloud_NoAccountsShort")
                : detail.Replace("\n", " ");
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogTestPassed", provider, logDetail));
            RestoreIdleListHint();
            await _dialogService.ShowAlertAsync(L.Get("Cloud_TestPassedTitle"),
                L.Get("Cloud_TestPassedBody", display, root, detail));
        }
        catch (OperationCanceledException)
        {
            ListStatusText = L.Get("Cloud_TestTimeout");
            IsListHintVisible = true;
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogTestTimeout"));
        }
        catch (Exception ex)
        {
            ListStatusText = ex.Message;
            IsListHintVisible = true;
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogTestError", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 退出登录：删 token/凭证文件；DLL 共用同一文件，退出后该源同步即失效，需二次确认
    [RelayCommand]
    private async Task SignOutAsync(string? provider)
    {
        if (IsBusy || IsSigningIn) return;
        var target = string.IsNullOrEmpty(provider) ? SelectedProvider : provider;
        var display = ProviderDisplayName(target);
        var isOAuth = target is "gdrive" or "onedrive";
        var confirmed = await _dialogService.ShowConfirmAsync(
            isOAuth ? L.Get("Cloud_SignOutOAuthTitle") : L.Get("Cloud_ClearCredTitle"),
            isOAuth
                ? L.Get("Cloud_SignOutOAuthBody", display)
                : L.Get("Cloud_ClearCredBody", display),
            isOAuth ? L.Get("Cloud_SignOutOAuthTitle") : L.Get("Cloud_ClearCredTitle"), L.Get("Common_Cancel"));
        if (!confirmed) return;
        try
        {
            IsBusy = true;
            await Task.Run(() => _cloudService.SignOut(target));
            // 退出后清空界面 secret（文件已删，留着旧值误导人）；其他表单项保持原样
            if (target == "r2") R2SecretKey = "";
            if (target == "s3") S3SecretKey = "";
            if (target == "webdav")
            {
                WebDavPassword = "";
                WebDavBearerToken = "";
            }
            SetListStatus(isOAuth ? L.Get("Cloud_SignedOut") : L.Get("Cloud_CredCleared"));
            LogService.Info(L.Get("LogCat_Cloud"), isOAuth ? L.Get("Cloud_SignedOut") : L.Get("Cloud_CredCleared"));
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogSignOutFailed", ex.Message));
            return;
        }
        finally
        {
            IsBusy = false;
        }
        RefreshProviderStatus();
        RefreshEffectiveRoot();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task SaveR2Async()
    {
        if (IsBusy) return;
        // 必填先验：缺谁报谁，免得裸调服务端吃英文错
        var missingR2 = new List<string>();
        if (string.IsNullOrWhiteSpace(R2AccountId)) missingR2.Add(L.Get("Cloud_AccountId"));
        if (string.IsNullOrWhiteSpace(R2AccessKeyId)) missingR2.Add("Access Key");
        if (string.IsNullOrWhiteSpace(R2SecretKey)) missingR2.Add("Secret Key");
        if (string.IsNullOrWhiteSpace(R2Bucket)) missingR2.Add("Bucket");
        if (missingR2.Count > 0)
        {
            SetListStatus(L.Get("Cloud_FillMissing", string.Join(L.Get("Common_ListSep"), missingR2)));
            return;
        }
        try
        {
            IsBusy = true;
            var path = await Task.Run(() => _cloudService.SaveR2Credentials(new R2Credentials(
                R2AccountId.Trim(), R2AccessKeyId.Trim(), R2SecretKey,
                R2Bucket.Trim(), R2KeyPrefix.Trim(), R2Endpoint.Trim())));
            SetListStatus(L.Get("Cloud_R2Saved"));
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogR2Saved", path));
            SyncProviderSelection("r2");
            RefreshEffectiveRoot();
            UpdateSignedInFlag();
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogR2SaveFailed", ex.Message));
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task SaveS3Async()
    {
        if (IsBusy) return;
        var missingS3 = new List<string>();
        if (string.IsNullOrWhiteSpace(S3AccessKeyId)) missingS3.Add("Access Key");
        if (string.IsNullOrWhiteSpace(S3SecretKey)) missingS3.Add("Secret Key");
        if (string.IsNullOrWhiteSpace(S3Bucket)) missingS3.Add("Bucket");
        if (string.IsNullOrWhiteSpace(S3Endpoint)) missingS3.Add("Endpoint");
        if (string.IsNullOrWhiteSpace(S3Region)) missingS3.Add("Region");
        if (missingS3.Count > 0)
        {
            SetListStatus(L.Get("Cloud_FillMissing", string.Join(L.Get("Common_ListSep"), missingS3)));
            return;
        }
        try
        {
            IsBusy = true;
            // 明文 HTTP 或跳过 TLS 校验会让密钥在传输中可被截获，保存前必须让用户知情确认
            if (S3AllowInsecureHttp || S3AllowInsecureTls)
            {
                var ok = await _dialogService.ShowConfirmAsync(L.Get("Cloud_InsecureTitle"),
                    L.Get("Cloud_InsecureBody"),
                    L.Get("Cloud_KeepSaving"), L.Get("Common_Cancel"));
                if (!ok)
                {
                    SetListStatus(L.Get("Cloud_S3SaveCancelled"));
                    return;
                }
            }
            var path = await Task.Run(() => _cloudService.SaveS3Credentials(new S3Credentials(
                S3AccessKeyId.Trim(), S3SecretKey, S3Bucket.Trim(),
                S3Endpoint.Trim(), S3Region.Trim(), S3KeyPrefix.Trim(),
                S3SignPayload, S3AllowInsecureHttp, S3AllowInsecureTls, S3CaCertPath.Trim())));
            SetListStatus(L.Get("Cloud_S3Saved"));
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogS3Saved", path));
            SyncProviderSelection("s3");
            RefreshEffectiveRoot();
            UpdateSignedInFlag();
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogS3SaveFailed", ex.Message));
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task SaveWebDavAsync()
    {
        if (IsBusy) return;
        var needsUser = _webDavAuth is "basic" or "auto" or "digest" or "ntlm" or "negotiate";
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(WebDavUrl)) missing.Add("URL");
        if (needsUser && string.IsNullOrWhiteSpace(WebDavUsername))
            missing.Add(L.Get("Cloud_WebDavUser"));
        if (_webDavAuth == "bearer" && string.IsNullOrWhiteSpace(WebDavBearerToken))
            missing.Add(L.Get("Cloud_WebDavToken"));
        if (missing.Count > 0)
        {
            SetListStatus(L.Get("Cloud_FillMissing", string.Join(L.Get("Common_ListSep"), missing)));
            return;
        }
        if (!int.TryParse(WebDavTimeout.Trim(), out var timeout) || timeout < 0 || timeout > 300)
        {
            SetListStatus(L.Get("Cloud_WebDavTimeoutInvalid"));
            return;
        }
        try
        {
            IsBusy = true;
            // 明文 HTTP / 跳过证书校验会让账号密码可被截获，保存前明确告知
            if (WebDavAllowInsecureHttp || WebDavAllowInsecureTls)
            {
                var ok = await _dialogService.ShowConfirmAsync(L.Get("Cloud_InsecureTitle"),
                    L.Get("Cloud_InsecureBody"), L.Get("Cloud_KeepSaving"), L.Get("Common_Cancel"));
                if (!ok)
                {
                    SetListStatus(L.Get("Cloud_WebDavSaveCancelled"));
                    return;
                }
            }
            var path = await Task.Run(() => _cloudService.SaveWebDavCredentials(new WebDavCredentials(
                WebDavUrl.Trim(), WebDavUsername.Trim(), WebDavPassword, _webDavAuth,
                WebDavBearerToken.Trim(), WebDavKeyPrefix.Trim(),
                WebDavAllowInsecureHttp, WebDavAllowInsecureTls, timeout, WebDavExtraHeaders)));
            SetListStatus(L.Get("Cloud_WebDavSaved"));
            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogWebDavSaved", path));
            SyncProviderSelection("webdav");
            RefreshEffectiveRoot();
            UpdateSignedInFlag();
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogWebDavSaveFailed", ex.Message));
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void BrowseCaCert()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = L.Get("Cloud_CaTitle"),
                Filter = L.Get("Cloud_CaFilter"),
                CheckFileExists = true,
            };
            if (!string.IsNullOrEmpty(S3CaCertPath) && System.IO.File.Exists(S3CaCertPath))
                dialog.InitialDirectory = System.IO.Path.GetDirectoryName(S3CaCertPath);
            if (dialog.ShowDialog() == true)
                S3CaCertPath = dialog.FileName;
        }
        catch (Exception ex)
        {
            SetListStatus(L.Get("Cloud_CaBrowseFailed"));
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogCaFailed", ex.Message));
        }
    }

    // 保存凭证后把下拉静默同步到对应源（服务侧已落盘，这里只做界面回显，不重触发变更提示）
    private void SyncProviderSelection(string id)
    {
        if (SelectedProvider == id) return;
        _syncingProvider = true;
        try { SelectedProvider = id; }
        finally { _syncingProvider = false; }
    }

    // 目录切换统一走这里：同目录直接跳过，否则先搬旧存档再切配置
    private async Task ApplyNewSyncPathAsync(string dir)
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            var current = string.IsNullOrEmpty(_syncPathText) ? null : _syncPathText;
            if (!string.IsNullOrEmpty(current) && string.Equals(
                    current.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                return;

            // 先搬旧存档再切配置，旧目录无存档则直接切换
            string? migrateFailure = null;
            if (!string.IsNullOrEmpty(current) && System.IO.Directory.Exists(current))
            {
                var migrateProgress = new Progress<string>(msg => SetListStatus(msg));
                var m = await _cloudService.MigrateSavesAsync(current, dir, migrateProgress);
                if (m.FailedFiles.Count > 0)
                {
                    LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogMigrateFailed", string.Join(", ", m.FailedFiles)));
                    migrateFailure = L.Get("Cloud_MigratePartial", m.MovedFiles, m.FailedFiles.Count);
                    SetListStatus(migrateFailure);
                }
                else if (m.MovedFiles > 0)
                {
                    SetListStatus(L.Get("Cloud_Migrated", m.MovedFiles));
                }
            }
            await _cloudService.SetSyncPathAsync(dir);
            await PromptRestartSteamAsync(L.Get("Cloud_SyncDirUpdated"));
            await RefreshCoreAsync();
            // 刷新会清空状态行，失败摘要需要保留
            if (migrateFailure != null)
                SetListStatus(migrateFailure);
        }
        catch (Exception ex)
        {
            SetListStatus(ex.Message);
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogChdirFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 页面底部提示的定时器持有本对象引用，窗口关闭时解绑，避免残留订阅
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
        try { _refreshCts?.Cancel(); } catch { }
        try { _signInCts?.Cancel(); } catch { }
        try { _infoCts?.Cancel(); } catch { }
        if (_statusTimer != null)
        {
            _statusTimer.Stop();
            _statusTimer.Tick -= StatusTimer_Tick;
            _statusTimer = null;
        }
        _refreshCts?.Dispose();
        _signInCts?.Dispose();
    }
}
