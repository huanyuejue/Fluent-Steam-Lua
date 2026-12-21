using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Controls.Primitives;
using iNKORE.UI.WPF.Modern.Helpers.Styles;
using Microsoft.Extensions.DependencyInjection;
using SteamLuaManager.Services;

namespace SteamLuaManager.Views;

// 内核历史版本窗口：和更新日志窗同一套主题窗样式，列出 GitHub 上的最新若干版本；
// 可任选一个版本安装（先卸载当前内核再安装所选版本），当前已安装版本打「当前版本」标签
public partial class KernelHistoryWindow : Window
{
    private readonly IOpenSteamToolService _service;
    private readonly IReadOnlyList<KernelReleaseInfo> _releases;
    private readonly Action? _onInstalled;
    private string? _installedVersion;
    private bool _busy;
    private CancellationTokenSource? _cts;

    public KernelHistoryWindow(IOpenSteamToolService service, IReadOnlyList<KernelReleaseInfo> releases,
        string? installedVersion, Action? onInstalled = null)
    {
        _service = service;
        _releases = releases;
        _installedVersion = installedVersion;
        _onInstalled = onInstalled;
        InitializeComponent();
        // 套主窗口同款主题窗样式与系统材质；标题栏高度设 0 隐藏系统标题栏，窗口内容自己排
        WindowHelper.SetUseModernWindowStyle(this, true);
        WindowHelper.SetCornerStyle(this, WindowCornerStyle.Round);
        TitleBar.SetHeight(this, 0);
        ApplyBackdrop();

        Title = L.Get("Ost_HistoryTitle");
        TitleText.Text = Title;
        HintText.Text = L.Get("Ost_HistoryHint", releases.Count);
        CloseButton.Content = L.Get("App_Close");
        // 安装过程中不让关窗：遮罩还在走，关掉会把流程打断
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        BuildList();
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

    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ========== 版本列表 ==========

    private static string NormalizeVersion(string? version) => (version ?? "").Trim().TrimStart('v', 'V');

    private bool IsCurrent(KernelReleaseInfo rel) =>
        !string.IsNullOrEmpty(_installedVersion)
        && string.Equals(NormalizeVersion(_installedVersion), NormalizeVersion(rel.Version), StringComparison.OrdinalIgnoreCase);

    private void BuildList()
    {
        VersionsPanel.Children.Clear();
        var divider = Application.Current.TryFindResource("DividerStrokeColorDefaultBrush") as Brush ?? Brushes.Gray;
        for (var i = 0; i < _releases.Count; i++)
        {
            if (i > 0)
            {
                VersionsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = divider,
                    Margin = new Thickness(0, 12, 0, 12)
                });
            }
            VersionsPanel.Children.Add(BuildItem(_releases[i], i == 0));
        }
    }

    private FrameworkElement BuildItem(KernelReleaseInfo rel, bool isLatest)
    {
        var secondary = Application.Current.TryFindResource("TextFillColorSecondaryBrush") as Brush ?? Brushes.Gray;
        var primary = Application.Current.TryFindResource("TextFillColorPrimaryBrush") as Brush ?? Brushes.Black;
        var panel = new StackPanel();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = rel.Version,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = primary,
            VerticalAlignment = VerticalAlignment.Center
        });
        // 最新版本与当前安装版本同级显示，同一条版本两边都对得上时两个标签并排
        if (isLatest)
            titleRow.Children.Add(MakeBadge(L.Get("Ost_HistoryLatest"), new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F))));
        if (IsCurrent(rel))
            titleRow.Children.Add(MakeBadge(L.Get("Ost_HistoryCurrent"),
                Application.Current.TryFindResource("AccentFillColorDefaultBrush") as Brush ?? Brushes.CadetBlue));
        head.Children.Add(titleRow);

        var date = new TextBlock
        {
            Text = rel.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "",
            FontSize = 12,
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        Grid.SetColumn(date, 1);
        head.Children.Add(date);
        panel.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(rel.ReleaseNotes))
        {
            panel.Children.Add(new TextBlock
            {
                Text = rel.ReleaseNotes,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = secondary,
                Margin = new Thickness(0, 6, 0, 0)
            });
        }

        var installButton = new Button
        {
            Content = L.Get("Ost_HistoryInstall"),
            Tag = rel,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(12, 4, 12, 4)
        };
        installButton.Click += InstallVersionButton_Click;
        panel.Children.Add(installButton);

        return panel;
    }

    private static Border MakeBadge(string text, Brush background) => new()
    {
        Margin = new Thickness(8, 0, 0, 0),
        Padding = new Thickness(7, 1, 7, 1),
        CornerRadius = new CornerRadius(9),
        VerticalAlignment = VerticalAlignment.Center,
        Background = background,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = Brushes.White
        }
    };

    // ========== 安装所选版本 ==========

    private async void InstallVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if ((sender as FrameworkElement)?.Tag is not KernelReleaseInfo rel) return;
        if (string.IsNullOrEmpty(rel.DownloadUrl))
        {
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Ost_HistoryNoDownload"));
            return;
        }
        if (!await ShowConfirmAsync(L.Get("Ost_HistoryInstallConfirmTitle"),
                L.Get("Ost_HistoryInstallConfirmBody", rel.Version)))
            return;
        if (SteamProcess.IsSteamRunning())
        {
            await ShowDialogAsync(L.Get("Main_DialogSteamBusy"), L.Get("Ost_HistorySteamRunning"));
            return;
        }

        _busy = true;
        _cts = new CancellationTokenSource();
        SetInteractionEnabled(false);
        try
        {
            ShowBusy(L.Get("Ost_HistoryUninstalling"));
            // 覆盖当前安装的版本：有旧内核文件就先整体卸载（含被禁用的 .off 形态与旧注入入口）
            if (_service.GetInstalledKernelFiles().Count > 0)
                await _service.UninstallAsync();

            ShowBusy(L.Get("Ost_HistoryInstalling", rel.Version));
            var status = new Progress<string>(msg => OverlayStatus.Text = msg);
            var progress = new Progress<int>(pct => UpdateBusyProgress(pct));
            await _service.InstallAsync(rel.DownloadUrl, status, progress, _cts.Token);

            await RefreshInstalledVersionAsync();
            HideBusy();
            _onInstalled?.Invoke();
            await ShowDialogAsync(L.Get("Main_InstDone"), L.Get("Main_InstDoneBody", rel.Version));
        }
        catch (OperationCanceledException)
        {
            HideBusy();
            // 取消可能发生在卸载之后，同步一下主界面的状态
            await RefreshInstalledVersionAsync();
            _onInstalled?.Invoke();
            await ShowDialogAsync(L.Get("Ost_HistoryCanceledTitle"), L.Get("Ost_HistoryCanceledBody"));
        }
        catch (Exception ex)
        {
            HideBusy();
            await RefreshInstalledVersionAsync();
            _onInstalled?.Invoke();
            await ShowDialogAsync(L.Get("Main_DialogError"), L.Get("Ost_HistoryInstallFailed", rel.Version, ex.Message));
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _busy = false;
            SetInteractionEnabled(true);
        }
    }

    // 卸载 / 安装都可能改变磁盘上的版本，回头列表里的「当前版本」标签要重贴
    private async Task RefreshInstalledVersionAsync()
    {
        try { _installedVersion = await _service.GetLocalVersionAsync(); }
        catch { _installedVersion = null; }
        BuildList();
    }

    private void SetInteractionEnabled(bool enabled)
    {
        CloseButton.IsEnabled = enabled;
        VersionsPanel.IsEnabled = enabled;
    }

    // ========== 遮罩层 ==========

    private void ShowBusy(string status)
    {
        OverlayGrid.Visibility = Visibility.Visible;
        OverlayStatus.Text = status;
        OverlayProgressBar.Visibility = Visibility.Collapsed;
        OverlayPercent.Visibility = Visibility.Collapsed;
        OverlayRing.Visibility = Visibility.Visible;
        OverlayRing.IsActive = true;
    }

    private void UpdateBusyProgress(int percent)
    {
        OverlayRing.IsActive = false;
        OverlayRing.Visibility = Visibility.Collapsed;
        OverlayProgressBar.Visibility = Visibility.Visible;
        OverlayPercent.Visibility = Visibility.Visible;
        OverlayProgressBar.Value = percent;
        OverlayPercent.Text = $"{percent}%";
    }

    private void HideBusy()
    {
        OverlayRing.IsActive = false;
        OverlayGrid.Visibility = Visibility.Collapsed;
    }

    private void OverlayCancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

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

    private async Task<bool> ShowConfirmAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = L.Get("Common_Confirm"),
            CloseButtonText = L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        return await ContentDialogGate.ShowAsync(dlg) == ContentDialogResult.Primary;
    }
}
