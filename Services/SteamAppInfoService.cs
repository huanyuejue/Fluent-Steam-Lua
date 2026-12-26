using SteamKit2;

namespace SteamLuaManager.Services;

/// <summary>
/// 通过 SteamKit2 匿名登录 + AppAccessToken 向 Steam 服务器查询完整 appinfo 的兜底实现。
/// 连接与登录为惰性单例，程序生命周期内复用同一条连接，多次查询走同一回调循环；
/// 服务器踢线/网络抖动导致断开后下次查询自动重连，不锁死。
/// </summary>
public sealed class SteamAppInfoService : ISteamAppInfoService, IDisposable
{
    private readonly Lazy<SteamClient> _client;
    private readonly Lazy<CallbackManager> _manager;
    private readonly Lazy<SteamUser> _user;
    private readonly Lazy<SteamApps> _apps;

    private volatile bool _loggedOn;
    private volatile bool _disposed;
    private Task? _callbackLoop;
    private CancellationTokenSource? _loopCts;
    private readonly SemaphoreSlim _logonLock = new(1, 1);
    private bool _handlersAttached;
    private TaskCompletionSource? _logonTcs;
    // 登录单飞：并发查询共享同一次登录尝试，各烧各的 20 秒超时是排队卡死的根因
    private Task<bool>? _logonTask;
    private readonly object _logonTaskLock = new();
    private const double CallbackTimeoutSeconds = 20;

    public SteamAppInfoService()
    {
        _client = new Lazy<SteamClient>(() => new SteamClient(), LazyThreadSafetyMode.ExecutionAndPublication);

        _manager = new Lazy<CallbackManager>(() => new CallbackManager(_client.Value), LazyThreadSafetyMode.ExecutionAndPublication);
        _user = new Lazy<SteamUser>(() => _client.Value.GetHandler<SteamUser>()!, LazyThreadSafetyMode.ExecutionAndPublication);
        _apps = new Lazy<SteamApps>(() => _client.Value.GetHandler<SteamApps>()!, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public void Dispose()
    {
        _disposed = true;
        try { _loopCts?.Cancel(); } catch { }
        try { _loopCts?.Dispose(); } catch { }
        _loopCts = null;
        try { _callbackLoop?.Wait(500); } catch { }
        _callbackLoop = null;
        if (_client.IsValueCreated)
        {
            try { _client.Value.Disconnect(); } catch { }
        }
        _logonLock.Dispose();
    }

    /// <summary>确保已连接并匿名登录。已登录直接复用；并发查询共享同一次尝试，不各烧各的超时。</summary>
    private async Task<bool> EnsureLoggedOnAsync(CancellationToken ct = default)
    {
        if (_loggedOn) return true;

        Task<bool> attempt;
        lock (_logonTaskLock)
        {
            if (_logonTask == null || _logonTask.IsCompleted)
                _logonTask = DoLogonAsync();
            attempt = _logonTask;
        }
        try
        {
            return await attempt.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 调用方取消不影响本次尝试，其他等待者继续用
            return false;
        }
    }

    // 单次登录尝试自带 20 秒预算；调用方取消只断自己的等待
    private async Task<bool> DoLogonAsync()
    {
        try
        {
            await _logonLock.WaitAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            if (_loggedOn) return true;
            if (_disposed) return false;

            EnsureLoopStarted();

            // 每次连接尝试用新的 TCS 等待本次登录结果：旧 TCS 可能已被上一次会话消费，
            // 复用会导致不断开连接就直接返回旧结果。旧会话的滞后回调若误触新 TCS，
            // 最多浪费一轮，下次查询会自动再试，自愈收敛。
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _logonTcs = tcs;
            try
            {
                _client.Value.Connect();
            }
            catch (Exception ex)
            {
                LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoConnectFailed", ex.Message));
                return false;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(CallbackTimeoutSeconds));
            try
            {
                await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoLogonTimeout"));
                return false;
            }
            return _loggedOn;
        }
        finally
        {
            _logonLock.Release();
        }
    }

    private void EnsureLoopStarted()
    {
        if (!_handlersAttached)
        {
            AttachLogonHandlers();
            _handlersAttached = true;
        }
        if (_callbackLoop == null || _callbackLoop.IsCompleted)
        {
            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _callbackLoop = Task.Run(() => RunCallbackLoop(token), token);
        }
    }

    private void RunCallbackLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                _manager.Value.RunWaitCallbacks(TimeSpan.FromMilliseconds(500));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoLoopError", ex.Message));
                try { Task.Delay(500, ct).Wait(ct); } catch { break; }
            }
        }
    }

    private void AttachLogonHandlers()
    {
        _manager.Value.Subscribe<SteamClient.ConnectedCallback>(_ => _user.Value.LogOnAnonymous());
        _manager.Value.Subscribe<SteamUser.LoggedOnCallback>(cb =>
        {
            _loggedOn = cb.Result == EResult.OK;
            if (!_loggedOn)
                LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoLogonFailed", cb.Result));
            _logonTcs?.TrySetResult();
        });
        _manager.Value.Subscribe<SteamClient.DisconnectedCallback>(cb =>
        {
            _loggedOn = false;
            // 只唤醒当前等待者按失败处理，不再锁死：下次查询会自动重连
            _logonTcs?.TrySetResult();
        });
    }

    public async Task<AppInfoQueryResult?> QueryFullAppInfoAsync(int appId, ulong accessToken, CancellationToken ct = default)
    {
        // accessToken 传 0 按公开 app 查询：多数游戏不需要 token，本地 token 表没有条目时靠它兜底
        if (!await EnsureLoggedOnAsync(ct).ConfigureAwait(false)) return null;

        var req = new SteamApps.PICSRequest((uint)appId, accessToken);
        var job = _apps.Value.PICSGetProductInfo(req, null);
        job.Timeout = TimeSpan.FromSeconds(CallbackTimeoutSeconds);
        try
        {
            var rs = await job.ToTask().ConfigureAwait(false);
#pragma warning disable CS8602
            foreach (var cb in rs.Results)
#pragma warning restore CS8602
            {
                if (cb == null) continue;
                if (cb.Apps.TryGetValue((uint)appId, out var info) && info != null)
                {
                    var kv = info.KeyValues;
                    var result = new AppInfoQueryResult();
                    result.AppName = kv["common"]?["name"]?.AsString() ?? $"App {appId}";

                    // depot 的 dlcappid 标记该仓库归属哪个 DLC app：listofdlc 会被服务端截断，
                    // 先攒着，等 listofdlc 读完再按固定顺序补充可从仓库映射到的条目
                    var dlcFromDepots = new List<int>();
                    var dlcFromDepotsSeen = new HashSet<int>();

                    var depotsNode = kv["depots"];
                    if (depotsNode != null)
                    {
                        LogService.Info(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoDepotCount", appId, depotsNode.Children.Count));
                        foreach (var depot in depotsNode.Children)
                        {
                            var name = depot.Name;
                            if (string.IsNullOrEmpty(name) || !char.IsDigit(name[0])) continue;
                            var depotFromApp = depot["depotfromapp"];
                            if (depotFromApp != null)
                            {
                                var fromAppVal = depotFromApp.AsString();
                                if (!string.IsNullOrEmpty(fromAppVal) && fromAppVal != appId.ToString())
                                    continue; // 跳过指向其他 app 的共享仓库
                            }
                            if (int.TryParse(name, out var id))
                            {
                                result.DepotIds.Add(id);
                                // 同一节点直取最新 gid：之前只记 depot 号丢了 gid，
                                // token 保护的游戏下游就只能判缺失、连试都不试
                                var gid = depot["manifests"]?["public"]?["gid"]?.AsString();
                                if (!string.IsNullOrEmpty(gid))
                                    result.DepotManifests[id] = gid;
                                // 同一 DLC 会挂多个 depot，先按首次出现去重，避免重复项堆在列表里
                                var dlcAppIdText = depot["dlcappid"]?.AsString();
                                if (!string.IsNullOrEmpty(dlcAppIdText) && int.TryParse(dlcAppIdText, out var dlcAppId)
                                    && dlcFromDepotsSeen.Add(dlcAppId))
                                    dlcFromDepots.Add(dlcAppId);
                            }
                        }
                    }
                    else
                    {
                        LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoNoDepotsNode", appId));
                    }

                    var dlcNode = kv["extended"]?["listofdlc"];
                    if (dlcNode != null)
                    {
                        var dlcText = dlcNode.AsString();
                        if (!string.IsNullOrWhiteSpace(dlcText))
                        {
                            var parts = dlcText.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            foreach (var part in parts)
                            {
                                if (int.TryParse(part, out var dlcId) && !result.DlcAppIds.Contains(dlcId))
                                    result.DlcAppIds.Add(dlcId);
                            }
                        }
                    }

                    // listofdlc 被截断时，用 depot 的 dlcappid 补齐；listofdlc 原有的顺序保持不变
                    var dlcSeen = new HashSet<int>(result.DlcAppIds);
                    foreach (var dlcId in dlcFromDepots)
                        if (dlcSeen.Add(dlcId))
                            result.DlcAppIds.Add(dlcId);

                    if (result.DepotIds.Count == 0 && result.DlcAppIds.Count == 0 && string.IsNullOrEmpty(result.AppName))
                        return null;

                    return result;
                }
            }
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoQueryTimeout", appId));
            return null;
        }
        catch (OperationCanceledException)
        {
            // 调用方主动取消
            return null;
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_AppInfo"), L.Get("Svc_AppInfoQueryFailed", appId, ex.Message));
            return null;
        }
    }
}
