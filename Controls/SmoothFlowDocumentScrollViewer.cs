using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace SteamLuaManager.Controls;

// FlowDocumentScrollViewer 的平滑滚动版：原生控件滚轮是一档一档 LineUp/LineDown 跳变，
// 这里接管滚轮（Ctrl+滚轮缩放仍交给基类），用和 SmoothScrollViewer 同一套缓动动画滚动内部滚动容器
public class SmoothFlowDocumentScrollViewer : FlowDocumentScrollViewer
{
    private ScrollViewer? _contentHost;
    private double _targetOffset;
    private bool _animating;
    private double _lastAnimatedValue;
    private const int AnimationDurationMs = 300;

    private static readonly DependencyProperty AnimatedOffsetProperty = DependencyProperty.Register(
        "AnimatedOffset", typeof(double), typeof(SmoothFlowDocumentScrollViewer),
        new PropertyMetadata(0.0, (d, e) =>
        {
            var viewer = (SmoothFlowDocumentScrollViewer)d;
            viewer._lastAnimatedValue = (double)e.NewValue;
            viewer._contentHost?.ScrollToVerticalOffset((double)e.NewValue);
        }));

    // 内部滚动容器（模板里的 PART_ContentHost），首次用时从模板取并挂上滚动变化监听
    private ScrollViewer? ContentHost
    {
        get
        {
            if (_contentHost != null) return _contentHost;
            ApplyTemplate();
            _contentHost = GetTemplateChild("PART_ContentHost") as ScrollViewer;
            if (_contentHost != null)
                _contentHost.ScrollChanged += OnContentScrollChanged;
            return _contentHost;
        }
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_contentHost != null) _contentHost.ScrollChanged -= OnContentScrollChanged;
        _contentHost = null;
        _ = ContentHost;
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        var host = ContentHost;
        // Ctrl+滚轮是基类的缩放操作，不抢
        if (host == null || e.Delta == 0 || host.ScrollableHeight <= 0
            || (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            base.OnPreviewMouseWheel(e);
            return;
        }

        e.Handled = true;
        SmoothScrollBy(-e.Delta);
    }

    // 按像素增量平滑滚动（正数向下），与 SmoothScrollViewer 同一手感：动画期间继续累加
    public void SmoothScrollBy(double deltaPixels)
    {
        var host = ContentHost;
        if (host == null || host.ScrollableHeight <= 0) return;

        var current = _animating ? _targetOffset : host.VerticalOffset;
        _targetOffset = Math.Clamp(current + deltaPixels, 0, host.ScrollableHeight);
        StartAnimation(host.VerticalOffset);
    }

    private void StartAnimation(double from)
    {
        var anim = new DoubleAnimation(from, _targetOffset, TimeSpan.FromMilliseconds(AnimationDurationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            _animating = false;
            _targetOffset = _contentHost?.VerticalOffset ?? 0;
        };
        _animating = true;
        BeginAnimation(AnimatedOffsetProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private void OnContentScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 动画帧引发的偏移与 _lastAnimatedValue 一致；偏差较大说明是外部滚动
        // （拖动滚动条等），打断动画并同步目标，避免下次滚轮跳变
        if (_animating && _contentHost != null && Math.Abs(_contentHost.VerticalOffset - _lastAnimatedValue) > 1.5)
        {
            // 移除动画会恢复属性基值，先同步到用户手动滚动的位置。
            SetValue(AnimatedOffsetProperty, _contentHost.VerticalOffset);
            BeginAnimation(AnimatedOffsetProperty, null);
            _animating = false;
            _targetOffset = _contentHost.VerticalOffset;
        }
    }
}
