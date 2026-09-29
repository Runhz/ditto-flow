using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DittoFlow.Services;

namespace DittoFlow;

public partial class PasteQueueHud : Window
{
    private DispatcherTimer? _autoCloseTimer;
    private bool _isFadingOut;

    public PasteQueueHud()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        var exStyle = NativeMethods.GetWindowLongPtr(helper.Handle, NativeMethods.GwlExStyle);
        var newExStyle = new IntPtr(exStyle.ToInt64() | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow);
        NativeMethods.SetWindowLongPtr(helper.Handle, NativeMethods.GwlExStyle, newExStyle);

        var screenWidth = SystemParameters.PrimaryScreenWidth;
        Left = (screenWidth - Width) / 2;
        Top = 26;
    }

    public void ShowStep(int current, int total, string preview)
    {
        _autoCloseTimer?.Stop();
        HudIcon.Text = "⚡";
        HudStepText.Text = $"连粘 ({current}/{total})";
        HudPreviewText.Text = string.IsNullOrWhiteSpace(preview) ? "[已就绪]" : preview.Replace("\r", " ").Replace("\n", " ").Trim();
        HudHintText.Text = "Ctrl+V 粘贴推进 · Esc 退出";
        HudCard.BorderBrush = System.Windows.Media.Brushes.DodgerBlue;

        // 淡出途中又开始新一轮连粘时要把淡出打断并重新淡入，否则淡出结束的 Hide() 会让 HUD 在流水线中途消失
        if (!IsVisible || _isFadingOut)
        {
            _isFadingOut = false;
            if (!IsVisible) { Opacity = 0; Show(); }
            var anim = new DoubleAnimation(1, TimeSpan.FromMilliseconds(180));
            BeginAnimation(OpacityProperty, anim);
        }
    }

    public void ShowCompleted(int total)
    {
        _autoCloseTimer?.Stop();
        HudIcon.Text = "✓";
        HudStepText.Text = "完成";
        HudPreviewText.Text = $"共 {total} 项内容已按序全部粘贴完毕";
        HudHintText.Text = "已完成";
        HudCard.BorderBrush = System.Windows.Media.Brushes.SeaGreen;

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            FadeOutAndHide();
        };
        _autoCloseTimer.Start();
    }

    public void ShowCancelled()
    {
        _autoCloseTimer?.Stop();
        HudIcon.Text = "✕";
        HudStepText.Text = "已取消";
        HudPreviewText.Text = "连粘流水线已中止退出";
        HudHintText.Text = "已取消";
        HudCard.BorderBrush = System.Windows.Media.Brushes.Gray;

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            FadeOutAndHide();
        };
        _autoCloseTimer.Start();
    }

    private void FadeOutAndHide()
    {
        _isFadingOut = true;
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
        anim.Completed += (_, _) => { if (_isFadingOut) { _isFadingOut = false; Hide(); } };
        BeginAnimation(OpacityProperty, anim);
    }
}
