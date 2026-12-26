using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Controls.Primitives;
using iNKORE.UI.WPF.Modern.Helpers.Styles;
using Microsoft.Extensions.DependencyInjection;
using SteamLuaManager.Controls;
using SteamLuaManager.Services;

namespace SteamLuaManager.Views;

// 更新日志窗口关闭后要去做什么：关闭 / 打开下载页 / 立即更新
public enum UpdateLogAction
{
    Close,
    OpenReleasePage,
    Update
}

// 更新日志窗口：套应用同款主题窗样式与背景材质（跟随亮暗主题），隐藏系统标题栏，
// 自己排标题区（可拖动）与底部按钮
public partial class UpdateLogWindow : Window
{
    public UpdateLogAction Action { get; private set; } = UpdateLogAction.Close;

    // 软件更新入口：标题和主按钮按是否有新版本决定
    public UpdateLogWindow(UpdateCheckResult result)
        : this(
            result.HasUpdate ? L.Get("App_UpdateAvailableTitle") : L.Get("App_VersionInfoTitle"),
            result.CurrentVersion.ToString(), result.TagName, result.ReleaseNotes,
            result.HasUpdate ? L.Get("App_UpdateNow") : null,
            L.Get("App_OpenDownloadPage"), L.Get("App_Later"))
    {
    }

    // 软件更新与内核更新共用同一个窗口：primaryText 为空时不显示主按钮（只读看日志的情况）
    public UpdateLogWindow(string title, string currentVersion, string latestVersion, string? releaseNotes,
        string? primaryText, string secondaryText, string cancelText, string? hint = null)
    {
        InitializeComponent();
        // 套主窗口同款主题窗样式与系统材质；标题栏高度设 0 隐藏系统标题栏，窗口内容自己排
        WindowHelper.SetUseModernWindowStyle(this, true);
        WindowHelper.SetCornerStyle(this, WindowCornerStyle.Round);
        TitleBar.SetHeight(this, 0);
        ApplyBackdrop();

        Title = title;
        TitleText.Text = title;
        CurrentVersionText.Text = $"{L.Get("App_CurrentVersion")}：{currentVersion}";
        LatestVersionText.Text = $"{L.Get("App_LatestVersion")}：{latestVersion}";
        if (!string.IsNullOrWhiteSpace(hint))
        {
            HintText.Text = hint;
            HintText.Visibility = Visibility.Visible;
        }

        if (string.IsNullOrEmpty(primaryText))
        {
            UpdateButton.Visibility = Visibility.Collapsed;
            OpenReleaseButton.IsDefault = true;
        }
        else
        {
            UpdateButton.Content = primaryText;
            UpdateButton.IsDefault = true;
        }
        OpenReleaseButton.Content = secondaryText;
        CloseButton.Content = cancelText;

        if (!string.IsNullOrWhiteSpace(releaseNotes))
        {
            LogBorder.Child = new SmoothFlowDocumentScrollViewer
            {
                MaxHeight = 400,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                // 控件自身也要这套设置：它不继承外部 TextBlock 样式，缺了会让正文回退到默认字体
                FontFamily = MarkdownRenderer.BodyFont,
                // 滚动条是浮在内容上的覆盖式，给文档留右侧内边距，文字才会提前换行让开滚动条
                Document = MarkdownRenderer.Render(releaseNotes, 15, MarkdownRenderer.ScrollBarGutter, MarkdownRenderer.LoadImageAsync),
                // 只读展示，关掉自带的查找/缩放工具条
                IsToolBarVisible = false,
                IsSelectionEnabled = true
            };
        }
        else
        {
            LogBorder.Child = new TextBlock
            {
                Text = L.Get("App_NoChangelog"),
                Opacity = 0.6
            };
        }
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

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        Action = UpdateLogAction.Update;
        Close();
    }

    private void OpenReleaseButton_Click(object sender, RoutedEventArgs e)
    {
        Action = UpdateLogAction.OpenReleasePage;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
