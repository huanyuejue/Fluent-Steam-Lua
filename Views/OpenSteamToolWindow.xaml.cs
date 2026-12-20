using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Threading;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Helpers.Styles;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SteamLuaManager.Models;
using SteamLuaManager.Services;

namespace SteamLuaManager.Views;

// OpenSteamTool 独立管理窗：内核安装/更新/启禁用/卸载/净化/取toml，外加入口注入方式切换。
// 逻辑从主窗口浮动子菜单迁移而来，仅承载内核管理，故用模态打开、一次只对一个窗口操作。
public partial class OpenSteamToolWindow : Window
{
    private readonly IOpenSteamToolService _service;
    private readonly ISteamPathService _steamPathService;
    private readonly ISteamResetService _resetService;
    private CancellationTokenSource? _kernelCts;
    private CancellationTokenSource? _tomlCts;
    private bool _tomlFetching;
    private bool _resetting;

    public OpenSteamToolWindow(IOpenSteamToolService service, ISteamPathService steamPathService, ISteamResetService resetService)
    {
        _service = service;
        _steamPathService = steamPathService;
        _resetService = resetService;
        InitializeComponent();
        // 套上 Modern 窗样式与系统材质，否则深色主题下白字落在默认白底窗上会整窗隐形
        WindowHelper.SetUseModernWindowStyle(this, true);
        WindowHelper.SetCornerStyle(this, WindowCornerStyle.Round);
        ApplyBackdrop();
        // {l:Loc} 绑定随语言自动刷新，代码里拼的状态文本得手动重建
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
        Closed += (_, _) => LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        Loaded += (_, _) => RefreshState();
    }

    // 材质跟随设置里的背景选择；浅色/深色分别走不同的 Acrylic 底色，纯色模式直接给实底
    private void ApplyBackdrop()
    {
        try
        {
            var backdropType = App.ServiceProvider?.GetRequiredService<ISettingsService>().Load().SelectedBackdrop
                               ?? "Acrylic10";
            if (!Enum.TryParse<BackdropType>(backdropType, true, out var parsedBackdrop))
                parsedBackdrop = BackdropType.Acrylic10;
            WindowHelper.SetSystemBackdropType(this, parsedBackdrop);
            var isLight = ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Light;
            if (parsedBackdrop == BackdropType.None)
            {
                Background = isLight
                    ? new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0xF5, 0xF5))
                    : new SolidColorBrush(Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E));
            }
            else
            {
                if (isLight)
                {
                    BackdropHelper.RemoveDarkMode(this);
                    WindowHelper.SetAcrylic10Color(this, Color.FromArgb(0xF0, 0xF5, 0xF5, 0xF5));
                }
                else
                {
                    WindowHelper.SetAcrylic10Color(this, Color.FromArgb(0xCC, 0x1E, 0x1E, 0x1E));
                    BackdropHelper.ApplyDarkMode(this);
                }
                Background = null;
            }
        }
        catch { }
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e) => RefreshState();

    private void RefreshState()
    {
        var steamPath = _service.GetSteamPath();
        SteamPathText.Text = steamPath ?? L.Get("Home_SteamNotFound");

        var installed = _service.IsInstalled;
        var disabled = _service.HasDisabledKernel;
        // 只有内核启用态才谈得上"注入入口配置"：禁用态入口已被改名，不能当成用户的选择
        var kernelReady = installed && !disabled;
        var entryState = kernelReady ? _service.GetEntryState() : InjectionEntryState.None;

        // 内核状态药丸：未安装灰 / 已禁用、缺入口、入口冲突黄 / 正常绿。
        // 缺入口与冲突内核本体都在、却不是可用的注入状态，必须区别于"已安装"，否则误导。
        // 先判禁用：禁用时本体已是 .off 形态，探测不到激活的 OpenSteamTool.dll，
        // 若按未安装分支会误报"未安装"，把已禁用的内核说成没装
        if (disabled)
        {
            KernelStateText.Text = L.Get("Ost_StatusDisabled");
            ApplyStatePill(PillTone.Yellow);
        }
        else if (!installed)
        {
            KernelStateText.Text = L.Get("Ost_StatusNotInstalled");
            ApplyStatePill(PillTone.Gray);
        }
        else if (entryState == InjectionEntryState.None)
        {
            KernelStateText.Text = L.Get("Ost_StatusNoEntry");
            ApplyStatePill(PillTone.Yellow);
        }
        else if (entryState == InjectionEntryState.BothActive)
        {
            KernelStateText.Text = L.Get("Ost_StatusConflict");
            ApplyStatePill(PillTone.Yellow);
        }
        else
        {
            KernelStateText.Text = L.Get("Ost_StatusRunning");
            ApplyStatePill(PillTone.Green);
        }

        // 有效注入方式：双入口冲突时不做"当前"归属，显示未选中（由横幅引导二选一）；
        // 正常单入口才显示其名字。内核未就绪时一律不显示方式，避免"已禁用"旁仍挂个入口名
        var mode = kernelReady ? _service.GetInjectionMode() : InjectionMode.None;
        InjectModeText.Text = entryState == InjectionEntryState.BothActive
            ? L.Get("Ost_StatusInjectUnselected")
            : mode switch
            {
                InjectionMode.Dwmapi => L.Get("Ost_InjectDwmapiName"),
                InjectionMode.Version => L.Get("Ost_InjectVersionName"),
                _ => L.Get("Ost_StatusInjectNone")
            };

        // 异常入口配置的横幅：缺入口=当前根本不会注入；冲突=两个都开着、实际以 version 为准。
        // 禁用/未安装时入口本就该是停用态，不算异常配置，不能对着已禁用的内核喊"缺入口"
        if (kernelReady && entryState == InjectionEntryState.None)
        {
            InjectWarningText.Text = L.Get("Ost_InjectWarnNone");
            InjectWarningBar.Visibility = Visibility.Visible;
        }
        else if (kernelReady && entryState == InjectionEntryState.BothActive)
        {
            InjectWarningText.Text = L.Get("Ost_InjectWarnBoth");
            InjectWarningBar.Visibility = Visibility.Visible;
        }
        else
        {
            InjectWarningBar.Visibility = Visibility.Collapsed;
        }

        // 双入口冲突时两侧都不勾选/不高亮，与"未选中"一致
        var cardMode = entryState == InjectionEntryState.BothActive ? InjectionMode.None : mode;
        SetCardActive(DwmapiBadge, DwmapiCheck, cardMode == InjectionMode.Dwmapi);
        SetCardActive(VersionBadge, VersionCheck, cardMode == InjectionMode.Version);
        ApplyCardActive(DwmapiCard, cardMode == InjectionMode.Dwmapi);
        ApplyCardActive(VersionCard, cardMode == InjectionMode.Version);

        // 入口切换要能改名，只在启用态开放；禁用/未安装时置灰
        DwmapiCard.Opacity = kernelReady ? 1.0 : 0.5;
        VersionCard.Opacity = kernelReady ? 1.0 : 0.5;

        InstallButton.IsEnabled = !installed && !disabled;
        UpdateButton.IsEnabled = kernelReady;
        UninstallButton.IsEnabled = kernelReady;
        ToggleButton.IsEnabled = installed || disabled;
        ToggleTitleText.Text = disabled ? L.Get("Main_KmEnable") : L.Get("Main_KmDisable");

        _ = UpdateVersionTextAsync();
    }

    private enum PillTone { Green, Yellow, Gray }

    // 状态药丸按语义取色：绿=正常可注入，黄=需处理（禁用/缺入口/冲突），灰=未安装
    private void ApplyStatePill(PillTone tone)
    {
        var (bg, fg) = tone switch
        {
            PillTone.Green => (Color.FromArgb(0x33, 0x6C, 0xCB, 0x5F), Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F)),
            PillTone.Yellow => (Color.FromArgb(0x33, 0xE8, 0xC3, 0x00), Color.FromArgb(0xFF, 0xE8, 0xC3, 0x00)),
            _ => (Color.FromArgb(0x1F, 0x80, 0x80, 0x80), Color.FromArgb(0xFF, 0x9E, 0x9E, 0x9E))
        };
        KernelStatePill.Background = new SolidColorBrush(bg);
        KernelStateText.Foreground = new SolidColorBrush(fg);
    }

    // 选中卡用强调色描边 + 淡强调底，其余回落到默认卡片色
    private void ApplyCardActive(Border card, bool active)
    {
        if (active)
        {
            card.BorderBrush = TryFindResource("SystemAccentColorBrush") as Brush ?? Brushes.Transparent;
            card.Background = new SolidColorBrush(Color.FromArgb(0x26, 0x0F, 0x6C, 0xBD));
        }
        else
        {
            card.BorderBrush = TryFindResource("CardStrokeColorDefaultBrush") as Brush ?? Brushes.Transparent;
            card.Background = TryFindResource("CardBackgroundFillColorDefaultBrush") as Brush ?? Brushes.Transparent;
        }
    }

    private static void SetCardActive(Border badge, UIElement check, bool active)
    {
        var vis = active ? Visibility.Visible : Visibility.Collapsed;
        badge.Visibility = vis;
        check.Visibility = vis;
    }

    private async Task UpdateVersionTextAsync()
    {
        try
        {
            var v = await _service.GetLocalVersionAsync();
            KernelVersionText.Text = string.IsNullOrEmpty(v) ? L.Get("Main_Unknown") : v;
            UpdateNewVersionBadge(v);
        }
        catch
        {
            KernelVersionText.Text = L.Get("Main_Unknown");
            KernelUpdateBadge.Visibility = Visibility.Collapsed;
        }
    }

    // 远端有更新时在版本号旁亮一个徽标。网络失败静默处理：这只是个提示，
    // 不该让"打不开更新源"变成界面上的错误
    private async void UpdateNewVersionBadge(string? localVersion)
    {
        if (string.IsNullOrEmpty(localVersion)) return;
        try
        {
            var remote = await _service.GetRemoteInfoAsync();
            if (string.IsNullOrEmpty(remote.Version)) return;
            // fork 仓库 tag 不带 v 前缀，老版本本地号带 v，统一剥掉再比
            if (!Version.TryParse(localVersion.Trim().TrimStart('v', 'V'), out var localVer)) return;
            if (!Version.TryParse(remote.Version.Trim().TrimStart('v', 'V'), out var remoteVer)) return;
            if (localVer >= remoteVer)
            {
                KernelUpdateBadge.Visibility = Visibility.Collapsed;
                return;
            }
            KernelUpdateBadgeText.Text = L.Get("Ost_NewVersionBadge");
            KernelUpdateBadge.Visibility = Visibility.Visible;
        }
        catch
        {
            KernelUpdateBadge.Visibility = Visibility.Collapsed;
        }
    }

    // 点徽标等同于点"更新"：复用同一条检查流程，避免两套逻辑分叉
    private void KernelUpdateBadge_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _ = UpdateKernelAsync();
    }

    // ========== 弹窗 ==========

    private async Task ShowDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            CloseButtonText = L.Get("Common_Confirm"),
            DefaultButton = ContentDialogButton.Close
        };
        await ContentDialogGate.ShowAsync(dlg);
    }

    private async Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primaryText ?? L.Get("Common_Confirm"),
            CloseButtonText = closeText ?? L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await ContentDialogGate.ShowAsync(dlg) == ContentDialogResult.Primary;
    }

    // ========== 遮罩层 ==========

    private void ShowKernelOverlay(string status)
    {
        KernelOverlayGrid.Visibility = Visibility.Visible;
        KernelOverlayStatus.Text = status;
        KernelOverlayHint.Visibility = Visibility.Collapsed;
        KernelOverlayProgressBar.Visibility = Visibility.Collapsed;
        KernelOverlayPercent.Visibility = Visibility.Collapsed;
        KernelOverlayRing.IsActive = true;
    }

    private void UpdateKernelOverlayProgress(int percent)
    {
        KernelOverlayRing.IsActive = false;
        KernelOverlayRing.Visibility = Visibility.Collapsed;
        KernelOverlayProgressBar.Visibility = Visibility.Visible;
        KernelOverlayPercent.Visibility = Visibility.Visible;
        KernelOverlayProgressBar.Value = percent;
        KernelOverlayPercent.Text = $"{percent}%";
    }

    private void ShowKernelDownloadHint() => KernelOverlayHint.Visibility = Visibility.Visible;

    private void HideKernelOverlay()
    {
        KernelOverlayRing.IsActive = false;
        KernelOverlayGrid.Visibility = Visibility.Collapsed;
    }

    private void KernelCancelButton_Click(object sender, RoutedEventArgs e)
    {
        _kernelCts?.Cancel();
        _tomlCts?.Cancel();
    }

    // ========== 操作 ==========

    private async void InstallButton_Click(object sender, RoutedEventArgs e) => await InstallKernelAsync();

    private async void UpdateButton_Click(object sender, RoutedEventArgs e) => await UpdateKernelAsync();

    private async void ToggleButton_Click(object sender, RoutedEventArgs e) => await ToggleKernelAsync();

    private async void UninstallButton_Click(object sender, RoutedEventArgs e) => await UninstallKernelAsync();

    private async void PurifyButton_Click(object sender, RoutedEventArgs e) => await ResetSteamEnvironmentAsync();

    private async void FetchTomlButton_Click(object sender, RoutedEventArgs e) => await FetchTomlFilesAsync();

    private async void DwmapiCard_Click(object sender, MouseButtonEventArgs e) =>
        await SwitchInjectionAsync(InjectionMode.Dwmapi);

    private async void VersionCard_Click(object sender, MouseButtonEventArgs e) =>
        await SwitchInjectionAsync(InjectionMode.Version);

    // ========== 活动条 ==========

    private async Task SwitchInjectionAsync(InjectionMode target)
    {
        if (_service.HasDisabledKernel)
        {
            await ShowDialogAsync(L.Get("Main_Tip"), L.Get("Ost_InjectNeedEnabled"));
            return;
        }
        if (!_service.IsInstalled)
        {
            await ShowDialogAsync(L.Get("Main_Tip"), L.Get("Main_InstalledNotFound"));
            return;
        }
        // 只有当前就是该入口的"单一激活"态才算无需切换；双入口冲突等异常态下
        // 点任一入口都应继续走下去，借这次切换把配置归一
        var entryState = _service.GetEntryState();
        var alreadySingle = (target == InjectionMode.Dwmapi && entryState == InjectionEntryState.Dwmapi)
                            || (target == InjectionMode.Version && entryState == InjectionEntryState.Version);
        if (alreadySingle) return;
        // 切换要重命名入口 DLL，Steam 占用时改不动，先关门禁
        if (SteamProcess.IsSteamRunning())
        {
            await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Ost_InjectNeedSteamClosed"));
            return;
        }
        if (!await ShowConfirmAsync(L.Get("Ost_InjectSwitchTitle"), L.Get("Ost_InjectSwitchBody"))) return;

        try
        {
            await _service.SwitchInjectionModeAsync(target);
            RefreshState();
            var name = target == InjectionMode.Dwmapi
                ? L.Get("Ost_InjectDwmapiName")
                : L.Get("Ost_InjectVersionName");
            var restart = await ShowConfirmAsync(
                L.Get("Ost_InjectSwitched"),
                L.Get("Ost_InjectSwitchedBody", name),
                L.Get("Main_FabRestart"),
                L.Get("Common_Confirm"));
            if (restart)
            {
                var result = SteamProcess.RestartSteam(_steamPathService);
                if (!result.Ok) await ShowDialogAsync(result.Title, result.Message);
            }
        }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Ost_InjectSwitchFailed", ex.Message));
        }
    }

    private async Task InstallKernelAsync()
    {
        if (_service.IsInstalled)
        {
            var confirmed = await ShowConfirmAsync(
                L.Get("Main_InstConfirmTitle"),
                L.Get("Main_InstConfirmBody"),
                L.Get("Main_Reinstall"));
            if (!confirmed) return;
        }

        try
        {
            var remote = await _service.GetRemoteInfoAsync();
            var version = remote.Version;
            var downloadUrl = remote.DownloadUrl;
            if (string.IsNullOrEmpty(downloadUrl))
            {
                await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_NoDownloadUrl"));
                return;
            }

            if (!await RunKernelDownloadAsync(downloadUrl))
                return;

            await ShowDialogAsync(L.Get("Main_InstDone"), L.Get("Main_InstDoneBody", version));
            RefreshState();
            // 装的就是远端最新版，横幅同样可以收起了
            WeakReferenceMessenger.Default.Send(new KernelUpdatedMessage());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_InstFailed", ex.Message));
        }
    }

    // 统一的内核下载流程，Install/Update 共用；返回 false 表示已取消
    private async Task<bool> RunKernelDownloadAsync(string downloadUrl)
    {
        ShowKernelOverlay(L.Get("Main_OvDownloading"));
        _kernelCts = new CancellationTokenSource();
        try
        {
            var status = new Progress<string>(msg => KernelOverlayStatus.Text = msg);
            var progress = new Progress<int>(pct => UpdateKernelOverlayProgress(pct));
            ShowKernelDownloadHint();
            await _service.InstallAsync(downloadUrl, status, progress, _kernelCts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _kernelCts?.Dispose();
            _kernelCts = null;
            HideKernelOverlay();
        }
    }

    private async Task UpdateKernelAsync()
    {
        if (!_service.IsInstalled)
        {
            await ShowDialogAsync(L.Get("Main_Tip"), L.Get("Main_NotInstalledBody"));
            return;
        }

        var localVersion = await _service.GetLocalVersionAsync() ?? L.Get("Main_Unknown");
        var localDisplay = localVersion;

        try
        {
            var remote = await _service.GetRemoteInfoAsync();
            var remoteVersion = remote.Version;
            var downloadUrl = remote.DownloadUrl;
            var releaseUrl = remote.ReleaseUrl;
            if (string.IsNullOrEmpty(downloadUrl))
            {
                await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_NoRemoteInfo"));
                return;
            }

            if (localVersion != L.Get("Main_Unknown"))
            {
                // fork 仓库 tag 不带 v 前缀（如 1.4.9），老版本本地号带 v（如 v1.4.7），统一去掉前缀再比对
                var localVer = Version.TryParse(localVersion.Trim().TrimStart('v', 'V'), out var lv) ? lv : null;
                var remoteVer = Version.TryParse(remoteVersion.Trim().TrimStart('v', 'V'), out var rv) ? rv : null;
                if (localVer != null && remoteVer != null && localVer >= remoteVer)
                {
                    await ShowDialogAsync(L.Get("Main_NoUpdate"), L.Get("Main_NoUpdateBody", localVersion, remoteVersion));
                    return;
                }
            }

            var updateDialog = new ContentDialog
            {
                Title = L.Get("Main_UpdateAvail"),
                Content = BuildKernelUpdateContent(localDisplay, remoteVersion, remote.ReleaseNotes),
                PrimaryButtonText = L.Get("Main_Update"),
                SecondaryButtonText = L.Get("Main_GoRelease"),
                CloseButtonText = L.Get("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            var dialogResult = await ContentDialogGate.ShowAsync(updateDialog);
            if (dialogResult == ContentDialogResult.Secondary)
            {
                Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true });
                return;
            }
            if (dialogResult != ContentDialogResult.Primary) return;

            if (!await RunKernelDownloadAsync(downloadUrl))
                return;

            await ShowDialogAsync(L.Get("Main_UpdDone"), L.Get("Main_UpdDoneBody", remoteVersion));
            RefreshState();
            // 已是最新版，主页那条"有新版本"横幅没有继续留着的理由
            WeakReferenceMessenger.Default.Send(new KernelUpdatedMessage());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_UpdCheckFailed", ex.Message));
        }
    }

    // 内核更新弹窗内容：版本卡片 + 更新说明区，与软件更新框保持同一套观感。
    // 说明只显示上游"更新内容"那一节，安装步骤放在发布页里看
    private static StackPanel BuildKernelUpdateContent(string localVersion, string remoteVersion, string releaseNotes)
    {
        var content = new StackPanel { MaxWidth = 460 };

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 16)
        };
        card.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "SurfaceStrokeColorDefaultBrush");
        card.BorderThickness = new Thickness(1);
        var cardStack = new StackPanel();
        cardStack.Children.Add(BuildVersionRow(L.Get("App_CurrentVersion"), localVersion));
        cardStack.Children.Add(BuildVersionRow(L.Get("App_LatestVersion"), remoteVersion));
        card.Child = cardStack;
        content.Children.Add(card);

        var logTitle = new TextBlock
        {
            Text = L.Get("App_Changelog"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        logTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        content.Children.Add(logTitle);

        var logBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            MaxHeight = 300,
            Padding = new Thickness(16, 12, 16, 12)
        };
        logBorder.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");
        logBorder.SetResourceReference(Border.BorderBrushProperty, "SurfaceStrokeColorDefaultBrush");
        logBorder.BorderThickness = new Thickness(1);

        if (!string.IsNullOrWhiteSpace(releaseNotes))
        {
            logBorder.Child = new FlowDocumentScrollViewer
            {
                MaxHeight = 280,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                // 与文档正文用同一份字体实例：不设会回退到默认字体，中文观感明显不一致
                FontFamily = MarkdownRenderer.BodyFont,
                Document = MarkdownRenderer.Render(releaseNotes),
                // 右侧留白避开滚动条（内边距由文档 PagePadding 控制，这里只管控件外边距）
                Margin = new Thickness(0, 0, 16, 0),
                IsToolBarVisible = false,
                IsSelectionEnabled = true
            };
        }
        else
        {
            logBorder.Child = new TextBlock
            {
                Text = L.Get("App_NoChangelog"),
                Opacity = 0.6
            };
        }
        content.Children.Add(logBorder);
        return content;
    }

    // 版本行：左标签右值，标签用次要色
    private static StackPanel BuildVersionRow(string label, string value)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        var labelText = new TextBlock { Text = label, Margin = new Thickness(0, 0, 8, 0), Opacity = 0.7 };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var valueText = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold };
        valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        row.Children.Add(labelText);
        row.Children.Add(valueText);
        return row;
    }

    private async Task ToggleKernelAsync()
    {
        if (_service.HasDisabledKernel)
        {
            try
            {
                var done = await _service.EnableKernelAsync();
                // 还原数为 0 说明原名本来就在、只清掉了历史残留副本：状态已归位，
                // 但仍要如实告知"没有文件需要恢复"，不能谎称恢复了若干文件
                await ShowDialogAsync(
                    L.Get("Main_EnableDone"),
                    done > 0 ? L.Get("Main_EnableDoneBody", done) : L.Get("Main_EnableDoneNothing"));
                RefreshState();
            }
            catch (Exception ex)
            {
                await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_EnableFailed", ex.Message));
            }
            return;
        }

        if (!_service.IsInstalled)
        {
            await ShowDialogAsync(L.Get("Main_Tip"), L.Get("Main_InstalledNotFound"));
            return;
        }
        // 禁用：重命名被加载的 DLL 不可靠，Steam 关闭门禁
        if (SteamProcess.IsSteamRunning())
        {
            await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Main_SteamRunningDisable"));
            return;
        }
        try
        {
            var done = await _service.DisableKernelAsync();
            await ShowDialogAsync(L.Get("Main_DisableDone"), L.Get("Main_DisableDoneBody", done));
            RefreshState();
        }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_DisableFailed", ex.Message));
        }
    }

    private async Task UninstallKernelAsync()
    {
        if (!_service.IsInstalled)
        {
            await ShowDialogAsync(L.Get("Main_Tip"), L.Get("Main_InstalledNotFound"));
            return;
        }

        // 文件被 Steam 占用时删不动，先关门禁；
        // 待删清单从磁盘实测而来，与确认文案同源，不会再出现写死三件套
        if (SteamProcess.IsSteamRunning())
        {
            await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Ost_UninstNeedSteamClosed"));
            return;
        }

        var files = _service.GetInstalledKernelFiles();
        var fileList = string.Join("\n", files.Select(f => "• " + f));
        var confirmed = await ShowConfirmAsync(
            L.Get("Main_UninstConfirmTitle"),
            L.Get("Main_UninstConfirmBody", fileList),
            L.Get("Main_Uninstall"));
        if (!confirmed) return;

        try
        {
            await _service.UninstallAsync();
            await ShowDialogAsync(L.Get("Main_UninstDone"), L.Get("Main_UninstDoneBody"));
            RefreshState();
        }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_UninstFailed", ex.Message));
        }
    }

    // 净化环境：把 Steam 恢复到刚安装时的纯净状态（保留游戏、存档与登录信息），
    // 下次启动 Steam 会自动重新下载客户端文件
    private async Task ResetSteamEnvironmentAsync()
    {
        if (_resetting) return;
        // 连确认框一起锁住：双击时 ContentDialog 会排队，不锁就可能把同一份计划问两遍
        _resetting = true;
        try
        {
            // 删客户端文件前 Steam 必须完全退出，否则占用的 DLL 删不动（更新器同款教训）
            if (SteamProcess.IsSteamRunning())
            {
                await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Reset_SteamRunning"));
                return;
            }

            SteamResetPlan plan;
            try
            {
                // 要遍历整棵目录算大小（一万多文件），别卡住 UI 线程
                plan = await Task.Run(() => _resetService.BuildPlan());
            }
            catch (Exception ex)
            {
                await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Reset_FailedBody", ex.Message));
                return;
            }

            if (plan.Count == 0)
            {
                await ShowDialogAsync(L.Get("Reset_NothingTitle"), L.Get("Reset_NothingBody"));
                return;
            }

            if (!await ShowResetConfirmAsync(plan)) return;

            // 确认框期间用户可能又把 Steam 打开了，删之前再确认一次
            if (SteamProcess.IsSteamRunning())
            {
                await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Reset_SteamRunning"));
                return;
            }

            SteamResetResult result;
            try
            {
                result = await Task.Run(() => _resetService.ExecuteAsync(plan));
            }
            catch (Exception ex)
            {
                await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Reset_FailedBody", ex.Message));
                return;
            }

            RefreshState();

            if (result.Failed.Count > 0)
            {
                await ShowDialogAsync(L.Get("Reset_PartialTitle"),
                    L.Get("Reset_PartialBody", result.RemovedCount, result.Failed.Count,
                        string.Join("\n", result.Failed.Take(20).Select(f => $"• {f}"))));
                return;
            }

            await ShowDialogAsync(L.Get("Reset_DoneTitle"),
                L.Get("Reset_DoneBody", result.RemovedCount, SteamResetService.FormatSize(result.FreedBytes)));

            if (await ShowConfirmAsync(L.Get("Reset_StartSteamTitle"), L.Get("Reset_StartSteamBody"),
                    L.Get("Reset_StartSteamOk"), L.Get("Common_Cancel")))
            {
                var launch = SteamProcess.LaunchSteam(_steamPathService);
                if (!launch.Ok) await ShowDialogAsync(launch.Title, launch.Message);
            }
        }
        finally
        {
            _resetting = false;
        }
    }

    // 净化确认框一次把「会删什么、会留什么、云存档风险」全摆出来
    private async Task<bool> ShowResetConfirmAsync(SteamResetPlan plan)
    {
        var secondary = Application.Current.TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var panel = new StackPanel { MaxWidth = 480 };

        panel.Children.Add(new TextBlock
        {
            Text = L.Get("Reset_ConfirmLead"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14
        });

        foreach (var key in new[] { "Reset_ConfirmBulletKernel", "Reset_ConfirmBulletClient", "Reset_ConfirmBulletConfig" })
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.Get(key),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = L.Get("Reset_ConfirmKeep"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = secondary,
            Margin = new Thickness(0, 10, 0, 0)
        });

        panel.Children.Add(new TextBlock
        {
            Text = L.Get("Reset_ConfirmSummary", plan.Count, SteamResetService.FormatSize(plan.TotalBytes)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0)
        });

        panel.Children.Add(new Border
        {
            Background = Application.Current.TryFindResource("SystemFillColorCautionBackgroundBrush") as Brush ?? Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 12, 0, 0),
            Child = new TextBlock
            {
                Text = L.Get("Reset_ConfirmWarn"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.TryFindResource("SystemFillColorCautionBrush") as Brush ?? Brushes.Orange
            }
        });

        var dlg = new ContentDialog
        {
            Title = L.Get("Reset_ConfirmTitle"),
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 440,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = L.Get("Reset_ConfirmOk"),
            CloseButtonText = L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        return await ContentDialogGate.ShowAsync(dlg) == ContentDialogResult.Primary;
    }

    private async Task FetchTomlFilesAsync()
    {
        // 防重入：上一次全流程（确认框/下载/结果框）没走完又点一次，
        // 两个 ContentDialog 互斥直接闪退（已实测）。静默吞掉，只记日志。
        if (_tomlFetching)
        {
            LogService.Info(L.Get("LogCat_Op"), L.Get("Main_LogTomlDupClick"));
            return;
        }
        _tomlFetching = true;
        try
        {
            await FetchTomlFilesCoreAsync();
        }
        finally
        {
            _tomlFetching = false;
        }
    }

    private async Task FetchTomlFilesCoreAsync()
    {
        // 先识别再问：把构建ID和两个SHA摆出来让用户确认，避免下错版本
        SteamDllTomlInfo? info;
        try
        {
            info = await _service.DetectSteamDllInfoAsync();
        }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_TomlDetectFailed", ex.Message));
            return;
        }

        if (info == null)
        {
            await ShowDialogAsync(L.Get("Main_SteamNotFoundTitle"), L.Get("Main_SteamNotFoundBody"));
            return;
        }

        var secondary = Application.Current.TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var fetchPanel = new StackPanel { MaxWidth = 560 };
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlResult"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 2)
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlBuildId"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(info.BuildId) ? L.Get("Main_Unknown") : info.BuildId,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = secondary
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlClientSha"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = info.ClientSha,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = secondary
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlUiSha"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = info.UiSha,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = secondary
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlWillFetch"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 2)
        });
        foreach (var (channel, component) in new[] { ("pattern", "steamclient"), ("pattern", "steamui"), ("ipc", "steamclient") })
        {
            var sha = component == "steamui" ? info.UiSha : info.ClientSha;
            fetchPanel.Children.Add(new TextBlock
            {
                Text = $"- {channel}/{component}/{sha}.toml",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = secondary,
                Margin = new Thickness(0, 4, 0, 0)
            });
        }
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlNotes"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 2)
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlOverwrite"),
            TextWrapping = TextWrapping.Wrap
        });
        fetchPanel.Children.Add(new TextBlock
        {
            Text = L.Get("Main_TomlAsk"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
        var fetchDialog = new ContentDialog
        {
            Title = L.Get("Main_TomlTitle"),
            Content = new ScrollViewer
            {
                Content = fetchPanel,
                MaxHeight = 440,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = L.Get("Main_Fetch"),
            CloseButtonText = L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        if (await ContentDialogGate.ShowAsync(fetchDialog) != ContentDialogResult.Primary) return;

        ShowKernelOverlay(L.Get("Main_OvFetchingToml"));
        _tomlCts = new CancellationTokenSource();
        IReadOnlyList<TomlFetchResult> results;
        try
        {
            var status = new Progress<string>(msg => KernelOverlayStatus.Text = msg);
            var progress = new Progress<int>(pct => UpdateKernelOverlayProgress(pct));
            ShowKernelDownloadHint();
            results = await _service.FetchTomlFilesAsync(info, status, progress, _tomlCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Main_TomlFailed", ex.Message));
            return;
        }
        finally
        {
            _tomlCts?.Dispose();
            _tomlCts = null;
            HideKernelOverlay();
        }

        var ok = results.Where(r => r.Success).ToList();
        var failed = results.Where(r => !r.Success).ToList();
        var notFound = failed.Where(r => r.NotFound).ToList();
        var netFailed = failed.Where(r => !r.NotFound).ToList();
        LogService.Info(L.Get("LogCat_Op"), L.Get("Main_LogTomlDone", ok.Count, failed.Count, notFound.Count));

        var resultPanel = new StackPanel { MaxWidth = 560 };
        if (ok.Count > 0)
        {
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlReady"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 2)
            });
            foreach (var r in ok)
            {
                resultPanel.Children.Add(new TextBlock
                {
                    Text = $"• {r.FileName}",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = secondary,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
        }
        if (notFound.Count > 0)
        {
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlNoUpstream"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 2)
            });
            foreach (var r in notFound)
            {
                resultPanel.Children.Add(new TextBlock
                {
                    Text = $"• {r.FileName}",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = secondary,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlBetaHint"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        if (netFailed.Count > 0)
        {
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlDlFailed"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 12, 0, 2)
            });
            foreach (var r in netFailed)
            {
                resultPanel.Children.Add(new TextBlock
                {
                    Text = $"• {r.FileName}：{r.Error}",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = secondary,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlCheckNet"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        // 全失败就别留重启按钮和重启文案：啥都没拿到，重启也没用
        var anyOk = ok.Count > 0;
        if (anyOk)
        {
            resultPanel.Children.Add(new TextBlock
            {
                Text = L.Get("Main_TomlRestartHint"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        var resultDialog = new ContentDialog
        {
            Title = failed.Count == 0 ? L.Get("Main_TomlDone") : L.Get("Main_TomlPartial"),
            Content = new ScrollViewer
            {
                Content = resultPanel,
                MaxHeight = 440,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = anyOk ? L.Get("Main_FabRestart") : L.Get("Common_Confirm"),
            SecondaryButtonText = anyOk ? L.Get("Common_Confirm") : null,
            DefaultButton = ContentDialogButton.Primary
        };
        var dialogResult = await ContentDialogGate.ShowAsync(resultDialog);
        if (!anyOk || dialogResult != ContentDialogResult.Primary) return;

        var restartResult = SteamProcess.RestartSteam(_steamPathService);
        if (!restartResult.Ok)
            await ShowDialogAsync(restartResult.Title, restartResult.Message);
    }
}
