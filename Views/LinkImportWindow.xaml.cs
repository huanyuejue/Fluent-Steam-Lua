using System.IO;
using System.Text;
using System.Windows;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Helpers.Styles;
using Microsoft.Extensions.DependencyInjection;
using SteamLuaManager.Services;
using SteamLuaManager.ViewModels;

namespace SteamLuaManager.Views;

// Steam 链接批量入库二级窗：每行一个商店链接（或纯 AppID），保存到 exe 旁 link_import.txt，
// 点“保存并入库”后由调用方（入库页）拿 ImportAppIds 走既有入库管线批量执行。
// 支持从浏览器拖拽链接进窗口（可多个）；纯文本拖到文本框仍走 TextBox 原生插入，不改原有行为。
public partial class LinkImportWindow : Window
{
    private static readonly string SavedLinksPath =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "link_import.txt");

    /// <summary>点“保存并入库”后调用方读取该列表开始批量入库；null 表示只是保存或关闭。</summary>
    public IReadOnlyList<int>? ImportAppIds { get; private set; }

    public LinkImportWindow(ScriptDownloadViewModel viewModel)
    {
        // 三个入库选项复选框直接绑定入库页 ViewModel，与主页面勾选状态实时互通
        DataContext = viewModel;
        InitializeComponent();
        Title = L.Get("Ruku_LinkWindowTitle");
        WindowHelper.SetUseModernWindowStyle(this, true);
        ApplyBackdrop();
        try
        {
            if (File.Exists(SavedLinksPath))
                LinksBox.Text = File.ReadAllText(SavedLinksPath, Encoding.UTF8);
        }
        catch { }
        UpdateCount();
    }

    private void UpdateCount()
    {
        var ids = ScriptDownloadViewModel.ParseAppIds(LinksBox.Text);
        CountText.Text = L.Get("Ruku_LinkParsedCount", ids.Count);
        // 预览直接列全部 AppID：一行里挤了多个链接时，只靠总数看不出漏没漏
        PreviewList.ItemsSource = ids;
    }

    private void LinksBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateCount();

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        LinksBox.Clear();
        LinksBox.Focus();
    }

    private bool SaveLinks()
    {
        try
        {
            File.WriteAllText(SavedLinksPath, LinksBox.Text ?? string.Empty, new UTF8Encoding(false));
            StatusText.Text = L.Get("Ruku_LinkSaved", ScriptDownloadViewModel.ParseAppIds(LinksBox.Text).Count);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = L.Get("Ruku_LinkSaveFailed", ex.Message);
            return false;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveLinks();

    private void SaveImportButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = ScriptDownloadViewModel.ParseAppIds(LinksBox.Text);
        if (ids.Count == 0)
        {
            StatusText.Text = L.Get("Ruku_LinkNone");
            return;
        }
        if (!SaveLinks()) return;
        ImportAppIds = ids;
        try { DialogResult = true; } catch { }
        Close();
    }

    // 浏览器拖链接常只给 URL/HTML 格式（无纯文本），TextBox 原生接不住：这里解析后按行追加
    private void Root_DragOver(object sender, DragEventArgs e) => LinkDropHelper.SetCopyIfLinkData(e);

    // 文本框和根容器共用这一份处理：拖放落在文本框里时，TextBox 会先按默认
    // 行为把文本插到光标处，粘在上一行尾部且不补换行，所以这里必须接管。
    private void Root_Drop(object sender, DragEventArgs e)
    {
        var lines = LinkDropHelper.ExtractLinkLines(e.Data);
        // 没有可识别的链接就交还给 TextBox 的原生插入，普通文本拖放行为不变
        if (lines.Count == 0) return;
        e.Handled = true;

        // 按行重建再拼，不依赖原文末尾是不是换行：末尾停在半个 \r 时
        // 直接 AppendLine 会和上一条粘成一行，两个链接都识别不出来
        var merged = (LinksBox.Text ?? "")
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim().TrimEnd('\0'))
            .Where(l => l.Length > 0)
            .ToList();

        var existing = new HashSet<string>(merged, StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (!existing.Add(line)) continue;
            merged.Add(line);
        }

        LinksBox.Text = string.Join("\n", merged);
        LinksBox.CaretIndex = LinksBox.Text.Length;
        LinksBox.Focus();
    }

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
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0xF5, 0xF5, 0xF5))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E));
            }
            else
            {
                if (isLight)
                {
                    BackdropHelper.RemoveDarkMode(this);
                    WindowHelper.SetAcrylic10Color(this, System.Windows.Media.Color.FromArgb(0xF0, 0xF5, 0xF5, 0xF5));
                }
                else
                {
                    WindowHelper.SetAcrylic10Color(this, System.Windows.Media.Color.FromArgb(0xCC, 0x1E, 0x1E, 0x1E));
                    BackdropHelper.ApplyDarkMode(this);
                }
                Background = null;
            }
        }
        catch { }
    }
}
