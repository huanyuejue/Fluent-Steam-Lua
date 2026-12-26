using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using CommunityToolkit.Mvvm.Messaging;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using SteamLuaManager.Models;
using SteamLuaManager.Services;
using SteamLuaManager.ViewModels;
using SteamLuaManager.Views;

namespace SteamLuaManager;

public partial class App : Application
{
    public static IServiceProvider? ServiceProvider { get; private set; }

    private Mutex? _singleInstanceMutex;

    /// <summary>单实例互斥量名称（fix 在 worker 子进程逻辑之后）。</summary>
    private const string SingleInstanceMutexName = "FluentSteamLuaManager_SingleInstance";

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private static ApplicationTheme GetSystemTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value == 1 ? ApplicationTheme.Light : ApplicationTheme.Dark;
        }
        catch { }
        return ApplicationTheme.Dark;
    }

    // 启动环境打点：窗口打不开 99% 是环境问题，屏幕/DPI/背景材质先记下来，
    // 下次再有人报同类问题直接比对，不用猜
    private static void LogStartupEnvironment()
    {
        try
        {
            LogService.Info(L.Get("LogCat_System"), L.Get("App_LogScreen", SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight, RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly));
        }
        catch (Exception ex) { LogService.Warn(L.Get("LogCat_System"), L.Get("App_LogScreenFailed", ex.Message)); }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // worker 子进程模式：仅用于成就/统计数据的读取与写回，
        // 通过进程启动时设置 SteamAppId 避免单进程上下文固定问题
        if (e.Args.Length >= 1 && e.Args[0] == "--worker")
        {
            int code;
            try
            {
                try
                {
                    var workerLang = new SettingsService().Load().Language;
                    LocalizationService.Instance.SetLanguage(workerLang);
                }
                catch { }
                code = StatsWorker.Run(e.Args);
            }
            catch
            {
                code = -1;
            }
            Shutdown(code);
            return;
        }

        // 授权提取 worker 子进程：一次性提取 AppTicket / ETicket 并写入结果文件
        if (e.Args.Length >= 3 && e.Args[0] == "--ticket-worker")
        {
            // 日志输出遵循用户设置：主进程传入第 4 个参数（1=开启）决定是否记录
            if (e.Args.Length >= 4 && e.Args[3] == "1")
            {
                LogService.SetEnabled(true);
                LogService.Info(L.Get("LogCat_Extract"), L.Get("App_WorkerArgs", string.Join("|", e.Args)));
            }
            int code;
            try
            {
                try
                {
                    var workerLang = new SettingsService().Load().Language;
                    LocalizationService.Instance.SetLanguage(workerLang);
                }
                catch { }
                code = TicketWorker.Run(e.Args[1], e.Args[2]);
            }
            catch (Exception ex)
            {
                LogService.Error(L.Get("LogCat_Extract"), L.Get("App_WorkerUnhandled", ex));
                code = -1;
            }
            if (LogService.IsEnabled)
                LogService.Info(L.Get("LogCat_Extract"), L.Get("App_WorkerExit", code));
            Shutdown(code);
            return;
        }

        // Steam Cloud 760 管理 worker：子进程只调用 cloud_redirect.dll 的 CLI 导出，
        // 不加载 hook DLL 到界面进程，也不参与单实例互斥。
        if (e.Args.Length >= 2 && e.Args[0] == "--cloud760-worker")
        {
            int code;
            try { code = Cloud760CliWorker.Run(e.Args); }
            catch { code = -1; }
            Shutdown(code);
            return;
        }

        // 单实例限制：已有实例时激活其窗口并退出（worker 子进程不参与）
        LocalizationService.Instance.SetLanguage(new SettingsService().Load().Language);
        var mutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            ActivateExistingInstance();
            System.Windows.MessageBox.Show(L.Get("App_AlreadyRunning"),
                L.Get("App_Title"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        _singleInstanceMutex = mutex;

        var services = new ServiceCollection();
        ConfigureServices(services);
        ServiceProvider = services.BuildServiceProvider();

        var settingsService = ServiceProvider.GetRequiredService<ISettingsService>();
        var settings = settingsService.Load();

        LocalizationService.Instance.SetLanguage(settings.Language);
        // 跟随系统语言时，系统显示语言变了要重新解析；手动选的语言不动
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        LogService.SetEnabled(settings.EnableLogging);
        try
        {
            // 新版首次启动打扫更新残留（备份目录、暂存目录、临时包），静默失败
            ServiceProvider.GetRequiredService<IAppUpdateService>().CleanupLeftoverUpdateFiles();
        }
        catch { }
        LogService.Info(L.Get("LogCat_System"), L.Get("App_StartupVersion", System.Reflection.Assembly.GetExecutingAssembly().GetName().Version));
        LogService.Info(L.Get("LogCat_System"), L.Get("App_OsInfo", Environment.OSVersion.VersionString, Environment.Version, Environment.Is64BitProcess ? "x64" : "x86"));
        var steamPathService = ServiceProvider.GetRequiredService<ISteamPathService>();
        LogService.Info(L.Get("LogCat_System"), L.Get("App_SteamPathLog", steamPathService.DetectSteamPath() ?? L.Get("App_PathNotFound")));
        RegisterGlobalLogging();
        LogStartupEnvironment();

        var mainWindow = ServiceProvider.GetRequiredService<MainWindow>();

        switch (settings.SelectedTheme)
        {
            case "Light":
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;
                break;
            case "Dark":
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Dark;
                break;
            default:
                ThemeManager.Current.ApplicationTheme = GetSystemTheme();
                break;
        }

        // 首帧布局崩溃兜底：个别机器（远程桌面/基础显示驱动/异 DPI）上
        // 亚克力背景或硬件渲染会导致 Show 直接炸，降级再试一次，
        // 还不行才弹框（带日志路径），不再静默死
        try
        {
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            LogService.Error(L.Get("LogCat_System"), L.Get("App_MainShowFailed", ex));
            try
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                mainWindow.UpdateBackdrop("None");
                mainWindow.Show();
            }
            catch (Exception ex2)
            {
                LogService.Error(L.Get("LogCat_System"), L.Get("App_CompatFailed", ex2));
                System.Windows.MessageBox.Show(
                    L.Get("App_WindowFailedBody", ex2.Message),
                    L.Get("App_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
        }

        // 启动时按出口 IP 所在地区自动选镜像加速源：大陆→gh-proxy.com，其它→直连
        _ = ApplyRegionMirrorAsync(settingsService);

        var autoLaunch = ServiceProvider.GetRequiredService<ITrainerAutoLaunchService>();
        autoLaunch.Start();
        mainWindow.Closed += (_, _) => autoLaunch.Dispose();

        if (settings.AutoCheckUpdateEnabled)
            _ = CheckUpdateOnStartupAsync(mainWindow);

        if (settings.AutoCheckKernelUpdateEnabled)
            _ = CheckKernelUpdateOnStartupAsync();

        // 商店页入库已启用时，启动顺手拉起桥接并核对组件版本。
        // 放在主窗口 Show 之后：更新确认要弹 ContentDialog，
        // 它依赖 UI 线程上已就绪的窗口，早了会静默失败
        if (settings.StorePageImportEnabled)
            _ = StartBridgeOnStartupAsync(mainWindow);

        // 云存档重定向开着时，启动比对已部署的 cloud_redirect.dll 与包内内嵌版本，
        // 包内带了新版就提示覆盖（Steam 会占用 DLL，必须先关闭）
        _ = CheckCloudRedirectDllOnStartupAsync(mainWindow);

        _ = Task.Run(async () =>
        {
            try
            {
                var depotService = ServiceProvider.GetRequiredService<ISteamDepotService>();
                await depotService.EnsureAllSourcesAsync();
            }
            catch { }
        });

        base.OnStartup(e);
    }

    // 主窗口标题带内核状态后缀（"标题 - 状态"），精确匹配拿不到窗口；
    // 这里按标题前缀遍历顶层窗口，中英文两种标题都能命中
    private static void ActivateExistingInstance()
    {
        try
        {
            var title = L.Get("App_Title");
            var legacyTitle = "Fluent Steam Lua 管理工具";
            var hwnd = FindWindowByTitlePrefix(title);
            if (hwnd == IntPtr.Zero && !title.Equals(legacyTitle, StringComparison.Ordinal))
                hwnd = FindWindowByTitlePrefix(legacyTitle);
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, 9); // SW_RESTORE
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    private static IntPtr FindWindowByTitlePrefix(string prefix)
    {
        var found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var sb = new System.Text.StringBuilder(512);
            if (GetWindowText(hWnd, sb, sb.Capacity) <= 0) return true;
            if (!sb.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            found = hWnd;
            return false; // 命中即停
        }, IntPtr.Zero);
        return found;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogService.Info(L.Get("LogCat_System"), L.Get("App_Exit"));
        LogService.Shutdown();
        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
        base.OnExit(e);
    }

    private void RegisterGlobalLogging()
    {
        DispatcherUnhandledException += (_, args) =>
            LogService.Exception(L.Get("App_UiUnhandled"), args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogService.Exception(L.Get("App_AppDomain"),
                args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? L.Get("App_UnknownError")));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            // SteamKit 内部服务器发现任务在无梯子时被 RST 是预期网络噪声，降为一行 Warn，
            // 其他未观察异常保持原样上报
            if (IsSteamNetworkNoise(args.Exception))
                LogService.Warn(L.Get("LogCat_Net"), L.Get("App_SteamNoise"));
            else
                LogService.Exception(L.Get("App_BackgroundError"), args.Exception);
            args.SetObserved();
        };
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent,
            new RoutedEventHandler(OnGlobalButtonClick));
    }

    private static bool IsSteamNetworkNoise(Exception ex)
    {
        // 调用栈含 SteamKit2 且异常链里有网络异常才算；其他一律按真实 bug 上报
        if (!ex.ToString().Contains("SteamKit2", StringComparison.Ordinal))
            return false;
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException ||
                e is System.Net.Http.HttpRequestException ||
                e is System.IO.IOException)
                return true;
        }
        return false;
    }

    private static void OnGlobalButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button) return;
        var desc = DescribeButtonContent(button.Content);
        if (string.IsNullOrEmpty(desc))
            desc = string.IsNullOrEmpty(button.Name) ? button.GetType().Name : button.Name;
        LogService.Info(L.Get("LogCat_Op"), L.Get("App_ClickLog", Views.MainWindow.CurrentPage ?? "?", desc));
    }

    private static string? DescribeButtonContent(object? content)
    {
        switch (content)
        {
            case string s when !string.IsNullOrWhiteSpace(s):
                return s;
            case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                return tb.Text;
            case Panel panel:
                foreach (var child in panel.Children)
                {
                    var desc = DescribeButtonContent(child);
                    if (!string.IsNullOrEmpty(desc)) return desc;
                }
                break;
        }
        return null;
    }

    /// <summary>
    /// 组件版本落后时的更新确认。
    /// 扩展被 Steam 内嵌浏览器加载后会常驻，替换文件必须重启 Steam 才生效，
    /// 所以只有扩展需要更新时单独提示这一点；单纯桥接更新重启进程即可。
    /// </summary>
    /// <summary>
    /// 启动时拉起桥接进程，并在组件版本落后时先征求用户意见。
    /// 版本确认必须回到 UI 线程：ContentDialog 依附窗口的视觉树，
    /// 后台线程直接调用会拿不到宿主而静默失败。
    /// </summary>
    private static async Task StartBridgeOnStartupAsync(Window owner)
    {
        try
        {
            // 等主窗口首帧落定，避免对话框抢在窗口之前创建
            await Task.Delay(1500);

            var bridge = ServiceProvider!.GetRequiredService<IBridgeServiceManager>();

            if (bridge.NeedsUpdate || bridge.NeedsExtensionUpdate)
            {
                var extNeedsUpdate = bridge.NeedsExtensionUpdate;
                // InvokeAsync 的结果是 Task<Task<bool>>：外层等派发完成，
                // 内层等对话框关闭，两次 await 才拿到用户的选择
                var accepted = await await owner.Dispatcher.InvokeAsync(
                    () => ShowComponentUpdatePromptAsync(owner, bridge, extNeedsUpdate));

                if (!accepted)
                {
                    LogService.Info(L.Get("LogCat_System"), L.Get("Bridge_LogUpdateDeferred"));
                    return;
                }

                var started = await bridge.EnsureStartedAsync().ConfigureAwait(false);

                // 更新完给出明确反馈：扩展换了文件必须重启 Steam 才生效，
                // 只换桥接则进程重启就已经是新版本，不需要额外动作
                var newBridgeVersion = bridge.GetDeployedVersion();
                var newExtVersion = bridge.GetDeployedExtensionVersion();
                await owner.Dispatcher.InvokeAsync(() =>
                    ShowComponentUpdatedNoticeAsync(owner, started, extNeedsUpdate, newBridgeVersion, newExtVersion));
                return;
            }

            if (!await bridge.EnsureStartedAsync().ConfigureAwait(false))
            {
                LogService.Warn(L.Get("LogCat_System"), L.Get("Bridge_LogStartupFailed"));
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_System"), L.Get("Bridge_LogStartupError", ex.Message));
        }
    }

    /// <summary>启动时检查云存档重定向 DLL：只在开关打开时比对，包内版本更新就提示覆盖。</summary>
    private static async Task CheckCloudRedirectDllOnStartupAsync(Window owner)
    {
        if (ServiceProvider == null) return;
        try
        {
            // 等主窗口首帧落定，避免更新提示窗口抢在主窗口之前创建
            await Task.Delay(1800);

            var cloudService = ServiceProvider.GetRequiredService<ICloudRedirectService>();
            var status = await cloudService.RefreshStatusAsync();
            // 开关关闭不检查：此时 DLL 用不用得上都无所谓，别拿更新打扰用户
            if (!status.CloudEnabled) return;

            var check = cloudService.CheckDeployedDll();
            if (check.State != CloudDllState.Outdated) return;

            var localVersion = CloudRedirectService.TryReadDllVersion(check.TargetPath);
            if (!CloudRedirectService.IsBundledVersionNewer(check.BundledVersion, localVersion))
            {
                LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateNotNewer", localVersion ?? "-", check.BundledVersion));
                return;
            }

            LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateFound", localVersion ?? "-", check.BundledVersion));
            var dialogService = ServiceProvider.GetRequiredService<IDialogService>();
            // 窗口里的本地版本跟包内标签统一成 v 前缀
            var localDisplay = string.IsNullOrEmpty(localVersion)
                ? L.Get("Cloud_DllVersionUnknown")
                : localVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? localVersion : "v" + localVersion;

            // 更新日志取内嵌 DLL 版本对应的 GitHub Release；拿不到也照常提示更新（窗口显示暂无更新日志）
            var release = await cloudService.GetBundledReleaseNotesAsync();
            var releaseUrl = release?.ReleaseUrl
                ?? $"https://github.com/huanyuejue/CloudRedirect/releases/tag/{Uri.EscapeDataString(check.BundledVersion)}";
            var action = await owner.Dispatcher.InvokeAsync(() =>
            {
                var window = new UpdateLogWindow(
                    L.Get("Cloud_DllUpdatePromptTitle"),
                    localDisplay,
                    check.BundledVersion,
                    release?.Notes,
                    L.Get("Cloud_DllUpdatePromptAccept"),
                    L.Get("App_OpenDownloadPage"),
                    L.Get("Cloud_DllUpdatePromptLater"),
                    L.Get("Cloud_DllUpdatePromptHint"))
                { Owner = owner };
                window.ShowDialog();
                return window.Action;
            });
            if (action == UpdateLogAction.OpenReleasePage)
            {
                LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateOpenRelease"));
                try { Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true }); } catch { }
                return;
            }
            if (action != UpdateLogAction.Update)
            {
                LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateDeferred"));
                return;
            }

            try
            {
                await Task.Run(() => cloudService.DeployDllOnly());
                var after = cloudService.CheckDeployedDll();
                if (after.State == CloudDllState.UpToDate)
                {
                    LogService.Info(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdated", check.BundledVersion));
                    await await owner.Dispatcher.InvokeAsync(() => dialogService.ShowAlertAsync(
                        L.Get("Cloud_DllUpdateDoneTitle"),
                        L.Get("Cloud_DllUpdateDoneBody", check.BundledVersion)));
                }
                else
                {
                    LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllUpdateUnchanged"));
                    await await owner.Dispatcher.InvokeAsync(() => dialogService.ShowAlertAsync(
                        L.Get("Cloud_DllUpdateFailedTitle"), L.Get("Cloud_DllUpdateFailed")));
                }
            }
            catch (Exception ex)
            {
                LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllDeployFailed", ex.Message));
                await await owner.Dispatcher.InvokeAsync(() => dialogService.ShowAlertAsync(
                    L.Get("Cloud_DllUpdateFailedTitle"), L.Get("Cloud_DllUpdateFailedBody", ex.Message)));
            }
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Cloud"), L.Get("Cloud_LogDllStartupCheckFailed", ex.Message));
        }
    }

    /// <summary>
    /// 组件更新完成后的结果提示。
    /// 扩展被 Steam 内嵌浏览器常驻加载，文件换了必须重启 Steam 才会用新版本，
    /// 这一步只提示、不代替用户操作；桥接更新已随进程重启生效。
    /// </summary>
    private static async Task ShowComponentUpdatedNoticeAsync(
        Window owner, bool started, bool extensionUpdated, string? bridgeVersion, string? extVersion)
    {
        try
        {
            var lines = new List<string>();

            if (started)
            {
                lines.Add(L.Get("Bridge_UpdatedDone"));
                if (!string.IsNullOrEmpty(bridgeVersion))
                    lines.Add(L.Get("Bridge_UpdatedBridgeVersion", bridgeVersion));
                if (extensionUpdated && !string.IsNullOrEmpty(extVersion))
                    lines.Add(L.Get("Bridge_UpdatedExtVersion", extVersion));
            }
            else
            {
                // 部署成功但进程没起来：功能处于不可用状态，说清楚让用户知道该重启
                lines.Add(L.Get("Bridge_UpdatedButNotStarted"));
            }

            if (extensionUpdated)
            {
                lines.Add(string.Empty);
                lines.Add(L.Get("Bridge_UpdatedRestartSteam"));
            }

            await ContentDialogGate.ShowAsync(new ContentDialog
            {
                Title = L.Get("Bridge_UpdatedTitle"),
                Content = new TextBlock
                {
                    Text = string.Join(Environment.NewLine, lines),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 460,
                    LineHeight = 20
                },
                CloseButtonText = L.Get("App_Close"),
                DefaultButton = ContentDialogButton.Close
            });
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_System"), L.Get("Bridge_LogUpdateNoticeFailed", ex.Message));
        }
    }

    /// <summary>组件版本落后时的确认对话框，只在 UI 线程调用。</summary>
    private static async Task<bool> ShowComponentUpdatePromptAsync(
        Window owner, IBridgeServiceManager bridge, bool extensionNeedsUpdate)
    {
        var lines = new List<string> { L.Get("Bridge_UpdatePromptIntro") };

        if (bridge.NeedsUpdate)
        {
            lines.Add(L.Get("Bridge_UpdatePromptBridge",
                bridge.GetDeployedVersion() ?? "-", bridge.GetBundledVersion() ?? "-"));
        }

        if (extensionNeedsUpdate)
        {
            lines.Add(L.Get("Bridge_UpdatePromptExtension",
                bridge.GetDeployedExtensionVersion() ?? "-", bridge.GetBundledExtensionVersion() ?? "-"));
            lines.Add(L.Get("Bridge_UpdatePromptRestartSteam"));
        }

        lines.Add(L.Get("Bridge_UpdatePromptConfirm"));

        var result = await ContentDialogGate.ShowAsync(new ContentDialog
        {
            Title = L.Get("Bridge_UpdatePromptTitle"),
            Content = new TextBlock
            {
                Text = string.Join(Environment.NewLine, lines),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 460,
                LineHeight = 20
            },
            PrimaryButtonText = L.Get("Bridge_UpdatePromptAccept"),
            CloseButtonText = L.Get("Bridge_UpdatePromptLater"),
            DefaultButton = ContentDialogButton.Primary
        });

        return result == ContentDialogResult.Primary;
    }

    private static async Task CheckUpdateOnStartupAsync(Window owner)
    {
        if (ServiceProvider == null) return;
        try
        {
            await Task.Delay(1200);
            var updateService = ServiceProvider.GetRequiredService<IUpdateService>();
            var result = await updateService.CheckForUpdateAsync();
            LogService.Info(L.Get("LogCat_Update"), L.Get("App_UpdateCheckDone", result.CurrentVersion, result.TagName, result.HasUpdate));
            if (!result.HasUpdate) return;

            await owner.Dispatcher.InvokeAsync(() => ShowUpdateLogDialogAsync(result));
        }
        catch { }
    }

    /// <summary>启动时检测配套内核更新，有新版本时通知主页显示横幅（静默失败）。</summary>
    private static async Task CheckKernelUpdateOnStartupAsync()
    {
        if (ServiceProvider == null) return;
        try
        {
            // 错开软件自检与主页初始化，避免启动期网络拥塞
            await Task.Delay(3000);
            var kernelService = ServiceProvider.GetRequiredService<IOpenSteamToolService>();
            if (!kernelService.IsInstalled) return;
            var localVersion = await kernelService.GetLocalVersionAsync();
            if (string.IsNullOrEmpty(localVersion)) return;
            var remoteVersion = (await kernelService.GetRemoteInfoAsync()).Version;
            // fork 仓库 tag 不带 v 前缀，老版本本地号带 v，统一去掉前缀再比对
            var localVer = Version.TryParse(localVersion.Trim().TrimStart('v', 'V'), out var lv) ? lv : null;
            var remoteVer = Version.TryParse(remoteVersion.Trim().TrimStart('v', 'V'), out var rv) ? rv : null;
            if (localVer == null || remoteVer == null || remoteVer <= localVer) return;
            LogService.Info(L.Get("LogCat_Update"), L.Get("App_KernelUpdateFound", localVersion, remoteVersion));
            WeakReferenceMessenger.Default.Send(new KernelUpdateAvailableMessage(localVersion, remoteVersion));
        }
        catch { }
    }

    /// <summary>弹出更新日志对话框（forceShow 时忽略版本比较，始终显示，供调试/查看更新日志用）。</summary>
    public static async Task ShowUpdateLogDialogAsync(bool forceShow = false)
    {
        if (ServiceProvider == null) return;
        try
        {
            var updateService = ServiceProvider.GetRequiredService<IUpdateService>();
            var result = await updateService.CheckForUpdateAsync();
            if (!forceShow && !result.HasUpdate) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            await dispatcher.InvokeAsync(() => ShowUpdateLogDialogAsync(result));
        }
        catch { }
    }

    private static UpdateLogWindow? _updateLogWindow;

    private static async Task ShowUpdateLogDialogAsync(UpdateCheckResult result)
    {
        // 同时只保留一个更新日志窗口：重复触发时把已有窗口带到前面
        if (_updateLogWindow != null)
        {
            _updateLogWindow.Activate();
            return;
        }

        var window = new UpdateLogWindow(result);
        if (Application.Current?.MainWindow is { } owner && !ReferenceEquals(owner, window))
            window.Owner = owner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _updateLogWindow = window;
        try
        {
            window.ShowDialog();
        }
        finally
        {
            _updateLogWindow = null;
        }

        if (window.Action == UpdateLogAction.OpenReleasePage)
            Process.Start(new ProcessStartInfo(result.ReleaseUrl) { UseShellExecute = true });
        else if (window.Action == UpdateLogAction.Update && result.HasUpdate)
            await RunAppUpdateAsync(result);
    }

    /// <summary>自更新流程：下载分包→暂存→启动更新器→退出，失败与取消留在框内提示。</summary>
    private static async Task RunAppUpdateAsync(UpdateCheckResult result)
    {
        if (ServiceProvider == null) return;
        IAppUpdateService appUpdate;
        try
        {
            appUpdate = ServiceProvider.GetRequiredService<IAppUpdateService>();
        }
        catch { return; }

        var versionText = new TextBlock
        {
            Text = L.Get("App_VersionRow", result.CurrentVersion, result.TagName),
            Margin = new Thickness(0, 0, 0, 4)
        };
        versionText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var statusText = new TextBlock
        {
            Text = L.Get("App_PreparingUpdate"),
            TextWrapping = TextWrapping.Wrap
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var progressBar = new System.Windows.Controls.ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = true,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var stack = new StackPanel { MaxWidth = 440 };
        stack.Children.Add(versionText);
        stack.Children.Add(statusText);
        stack.Children.Add(progressBar);

        // 进度框只留关闭键充当取消；成功时随进程退出而消失，无需编程式关闭
        var dialog = new ContentDialog
        {
            Title = L.Get("App_UpdatingTitle"),
            Content = stack,
            CloseButtonText = L.Get("App_Cancel")
        };
        using var cts = new CancellationTokenSource();
        dialog.Closing += (_, _) => { try { cts.Cancel(); } catch { } };
        var showTask = ContentDialogGate.ShowAsync(dialog);

        var status = new Progress<string>(msg => statusText.Text = msg);
        var progress = new Progress<int>(pct =>
        {
            progressBar.IsIndeterminate = false;
            progressBar.Value = pct;
        });
        try
        {
            var staged = await appUpdate.DownloadAndStageAsync(result, status, progress, cts.Token);
            statusText.Text = L.Get("App_StartingUpdater");
            progressBar.IsIndeterminate = true;
            if (!appUpdate.TryStartUpdater(staged))
            {
                statusText.Text = L.Get("App_UpdaterStartFailed");
                progressBar.IsIndeterminate = false;
                progressBar.Value = 0;
                dialog.CloseButtonText = L.Get("App_Close");
                await showTask;
                return;
            }
            // 更新程序已接管，直接退出
            Application.Current?.Shutdown();
            await showTask;
        }
        catch (OperationCanceledException)
        {
            LogService.Info(L.Get("LogCat_Update"), L.Get("App_UserCancelledUpdate"));
            await showTask;
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Update"), L.Get("App_UpdateFailedLog", ex.Message));
            statusText.Text = L.Get("App_UpdateFailedBody", ex.Message);
            progressBar.IsIndeterminate = false;
            progressBar.Value = 0;
            dialog.CloseButtonText = L.Get("App_Close");
            await showTask;
        }
    }

    // 启动时按出口 IP 所在地区选镜像加速源：中国大陆走 gh-proxy.com，其它地区默认直连；
    // 探测失败就不动现有设置。写回的值由 SettingsViewModel 的 SettingsChanged 同步到设置页
    private static async Task ApplyRegionMirrorAsync(ISettingsService settingsService)
    {
        try
        {
            var http = ServiceProvider?.GetRequiredService<IHttpClientProvider>();
            if (http == null) return;
            var isChina = await IpRegionDetector.IsMainlandChinaAsync(http);
            if (isChina == null) return;

            var target = isChina.Value ? GitHubMirror.ChinaDefaultHost : GitHubMirror.DirectKey;
            var settings = settingsService.Load();
            if (string.Equals(settings.ManifestMirror, target, StringComparison.OrdinalIgnoreCase)) return;
            settings.ManifestMirror = target;
            settingsService.Save(settings);
        }
        catch { }
    }

    // 跟随系统语言时，Windows 显示语言变了就重新解析；手动选的固定语言不动
    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Locale)) return;
        try
        {
            var settings = ServiceProvider?.GetRequiredService<ISettingsService>().Load();
            if (settings == null || !LocalizationService.IsFollowSystem(settings.Language)) return;
            Application.Current?.Dispatcher.Invoke(() =>
                LocalizationService.Instance.SetLanguage(LocalizationService.GetSystemLanguage()));
        }
        catch { }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<ISteamPathService, SteamPathService>();
        services.AddSingleton<ILuaFileManager, LuaFileManager>();
        services.AddSingleton<IArchiveImportService, ArchiveImportService>();
        services.AddSingleton<ISteamApiService, SteamApiService>();
        services.AddSingleton<ISteamManifestService, SteamManifestService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IBridgeServiceManager, BridgeServiceManager>();
        services.AddSingleton<IExtensionStateService, ExtensionStateService>();
        services.AddSingleton<ISteamUpdateBlocker, SteamUpdateBlocker>();
        services.AddSingleton<IHttpClientProvider, HttpClientProvider>();
        services.AddSingleton<ISteamDepotService, SteamDepotService>();
        services.AddSingleton<ISteamManifestRepoService, SteamManifestRepoService>();
        services.AddSingleton<ISteamAppInfoService, SteamAppInfoService>();
        services.AddSingleton<ISteamAccountService, SteamAccountService>();
        services.AddSingleton<IOpenSteamToolService, OpenSteamToolService>();
        services.AddSingleton<ISteamResetService, SteamResetService>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<IFeedbackService, FeedbackService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddSingleton<ICloudRedirectService, CloudRedirectService>();
        services.AddSingleton<ISteam760CloudService, Steam760CloudService>();
        services.AddSingleton<ITrainerService, TrainerService>();
        services.AddSingleton<ITrainerAutoLaunchService, TrainerAutoLaunchService>();
        services.AddSingleton<ISteamAchievementService, SteamAchievementService>();
        services.AddSingleton<SteamTicketExtractor>();
        services.AddSingleton<IAuthorizationService, AuthorizationService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IManifestHubService, ManifestHubService>();
        services.AddSingleton<HubManifestFetcher>();
        services.AddSingleton<CodeCdnManifestFetcher>();
        services.AddSingleton<CdnServerListService>();
        services.AddSingleton<HubManifestMonitorService>();
        services.AddSingleton<CodeManifestMonitorService>();
        services.AddSingleton<IManifestHubKeyService, ManifestHubKeyService>();
        services.AddSingleton<IOnlineFixService, OnlineFixService>();
        services.AddSingleton<ICrackToolService, CrackToolService>();

        services.AddTransient<MainViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<ScriptDownloadViewModel>();
        services.AddTransient<ExtractionViewModel>();
        services.AddTransient<TrainerViewModel>();
        services.AddTransient<AchievementViewModel>();
        services.AddTransient<AuthorizationViewModel>();
        services.AddTransient<CloudSaveViewModel>();
        services.AddTransient<OnlineFixViewModel>();
        services.AddTransient<FamilyShareViewModel>();
        services.AddTransient<CrackToolViewModel>();
        services.AddTransient<ManifestViewModel>();
        services.AddTransient<MainWindow>();
    }
}
