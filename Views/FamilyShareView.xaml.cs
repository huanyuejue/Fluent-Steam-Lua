using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using SteamLuaManager.ViewModels;

namespace SteamLuaManager.Views;

public partial class FamilyShareView : UserControl
{
    public FamilyShareView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            // 每次切到这一页都重新读一遍内核配置：用户可能在外面改过 toml，
            // 也可能刚在别的页面启停过游戏
            if (DataContext is FamilyShareViewModel vm && vm.LoadCommand.CanExecute(null))
                vm.LoadCommand.Execute(null);
        };
        // 两栏靠可见性切换，淡入由这里统一接管，和修改器页保持同一手感
        EnabledPanel.IsVisibleChanged += OnPanelIsVisibleChanged;
        DisabledPanel.IsVisibleChanged += OnPanelIsVisibleChanged;
    }

    private void EnabledTab_Checked(object sender, RoutedEventArgs e)
    {
        if (DataContext is FamilyShareViewModel vm) vm.IsShowingEnabled = true;
        SwitchTab();
    }

    private void DisabledTab_Checked(object sender, RoutedEventArgs e)
    {
        if (DataContext is FamilyShareViewModel vm) vm.IsShowingEnabled = false;
        SwitchTab();
    }

    /// <summary>换栏时回到顶部并清掉上一栏的搜索词，否则会带着旧筛选看新列表。</summary>
    private void SwitchTab()
    {
        // 只清 ViewModel 一侧，双向绑定会把输入框一起清掉；
        // 两边都写会触发两轮筛选，白算一遍
        if (DataContext is FamilyShareViewModel vm) vm.SearchText = string.Empty;
        if (ListScrollViewer != null) ListScrollViewer.ScrollToVerticalOffset(0);
    }

    private static void OnPanelIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue && sender is FrameworkElement element)
        {
            element.Opacity = 0;
            var animation = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromSeconds(0.2),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            element.BeginAnimation(FrameworkElement.OpacityProperty, animation);
        }
    }

    private void ListScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;
        // 还剩 1.5 屏以内就补下一页；LoadMoreAsync 内部有防重入
        if (scrollViewer.ScrollableHeight <= 0) return;
        if (scrollViewer.ScrollableHeight - scrollViewer.VerticalOffset >= scrollViewer.ViewportHeight * 1.5)
            return;
        if (DataContext is FamilyShareViewModel vm)
            _ = vm.LoadMoreAsync();
    }
}
