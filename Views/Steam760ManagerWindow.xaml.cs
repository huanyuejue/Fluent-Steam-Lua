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
using SteamLuaManager.Models;
using SteamLuaManager.Services;

namespace SteamLuaManager.Views;

internal static class Steam760FormatSize
{
    public static string Text(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        return $"{kb / 1024.0:0.##} MB";
    }
}

public sealed class Steam760FileItem
{
    private readonly Steam760File _file;

    public Steam760FileItem(Steam760File file)
    {
        _file = file;
        var slash = file.Name.LastIndexOf('/');
        DisplayName = slash >= 0 ? file.Name[(slash + 1)..] : file.Name;
        DirectoryText = slash > 0 ? file.Name[..slash] : string.Empty;
    }

    public string DisplayName { get; }
    public string DirectoryText { get; }
    public string Name => _file.Name;
    public string Path => _file.Path;
    public string SizeText => Steam760FormatSize.Text(_file.Size);
    public string ModifiedText => _file.ModifiedTime?.ToString("yyyy-MM-dd HH:mm") ?? string.Empty;
    public Visibility DirectoryVisibility => DirectoryText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    internal string SourcePath => _file.Path;
}

/// <summary>Steam Cloud 760 文件详情：一个游戏一张卡片，下方列出这个游戏在 fsl/&lt;appId&gt;/ 下的文件。</summary>
public partial class Steam760ManagerWindow : Window
{
    private readonly ISteam760CloudService _service;
    private readonly GameInfo _game;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private List<Steam760FileItem> _files = new();

    public Steam760ManagerWindow(ISteam760CloudService service, GameInfo game)
    {
        _service = service;
        _game = game;
        InitializeComponent();
        DataContext = game;
        var name = string.IsNullOrWhiteSpace(game.GameName) ? $"AppID: {game.AppId}" : game.GameName;
        Title = $"{name} · {L.Get("Cloud_Steam760_WindowTitle")}";
        // 和主窗口/内核历史窗同一套现代窗口样式：不设它时新窗口是白底，而 App 的
        // TextFillColorPrimaryBrush 是白色，文字和按钮就都看不见（表现为一片空白）。
        WindowHelper.SetUseModernWindowStyle(this, true);
        WindowHelper.SetCornerStyle(this, WindowCornerStyle.Round);
        TitleBar.SetHeight(this, 0);
        ApplyBackdrop();
        Loaded += async (_, _) => await RefreshAsync();
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        };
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

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshButton.IsEnabled = false;
        DeleteAllButton.IsEnabled = false;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        StatusText.Text = L.Get("Cloud_Steam760_Loading");
        try
        {
            var inventory = await _service.ListAsync(ct);
            var files = inventory.Files
                .Where(f => f.AppId == _game.AppId.ToString())
                .OrderByDescending(f => f.ModifiedTime ?? DateTime.MinValue)
                .ThenBy(f => f.Name)
                .ToList();
            _files = files.Select(f => new Steam760FileItem(f)).ToList();
            FilesList.ItemsSource = _files;
            EmptyText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var total = files.Sum(f => f.Size);
            FileSummaryText.Text = L.Get("Cloud_Steam760_FileSummary", _files.Count, Steam760FormatSize.Text(total));
            var identity = string.IsNullOrEmpty(inventory.Identity) ? "—" : inventory.Identity;
            StatusText.Text = _files.Count == 0
                ? L.Get("Cloud_Steam760_Empty")
                : L.Get("Cloud_Steam760_Summary", identity, _files.Count, Steam760FormatSize.Text(total));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            FilesList.ItemsSource = null;
            _files = new List<Steam760FileItem>();
            EmptyText.Visibility = Visibility.Collapsed;
            FileSummaryText.Text = string.Empty;
            StatusText.Text = L.Get("Cloud_Steam760_LoadFailed", ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
            DeleteAllButton.IsEnabled = _files.Count > 0;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void DeleteFile_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is not FrameworkElement { DataContext: Steam760FileItem file }) return;
        var confirm = System.Windows.MessageBox.Show(this, L.Get("Cloud_Steam760_DeleteFileConfirm", file.Name), Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            _busy = true;
            RefreshButton.IsEnabled = false;
            DeleteAllButton.IsEnabled = false;
            StatusText.Text = L.Get("Cloud_Steam760_Deleting", file.Name);
            await _service.DeleteAsync(file.SourcePath);
            _busy = false;
            await RefreshAsync();
            StatusText.Text = L.Get("Cloud_Steam760_Deleted", file.Name);
        }
        catch (Exception ex)
        {
            var message = L.Get("Cloud_Steam760_DeleteFailed", ex.Message);
            // 批量删除可能删掉一部分后才失败，列表要回到真实状态
            _busy = false;
            if (IsVisible) await RefreshAsync();
            StatusText.Text = message;
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
            DeleteAllButton.IsEnabled = _files.Count > 0;
        }
    }

    private async void DeleteGame_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var files = _files.ToList();
        if (files.Count == 0) return;
        var confirm = System.Windows.MessageBox.Show(this,
            L.Get("Cloud_Steam760_DeleteGameConfirm", _game.AppId.ToString(), files.Count), Title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            _busy = true;
            RefreshButton.IsEnabled = false;
            DeleteAllButton.IsEnabled = false;
            var progress = new Progress<(int Done, int Total)>(p =>
                StatusText.Text = L.Get("Cloud_Steam760_DeletingMany", p.Done, p.Total));
            await _service.DeleteManyAsync(files.Select(f => f.SourcePath).ToList(), progress);
            _busy = false;
            await RefreshAsync();
            StatusText.Text = L.Get("Cloud_Steam760_DeletedGame", _game.AppId.ToString());
        }
        catch (Exception ex)
        {
            var message = L.Get("Cloud_Steam760_DeleteFailed", ex.Message);
            // DeleteManyAsync 保留已成功的删除，界面必须重新读取剩余文件
            _busy = false;
            if (IsVisible) await RefreshAsync();
            StatusText.Text = message;
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
            DeleteAllButton.IsEnabled = _files.Count > 0;
        }
    }
}