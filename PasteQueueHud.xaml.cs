using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DittoFlow.Services;
using ShapesPath = System.Windows.Shapes.Path;

namespace DittoFlow;

public partial class PasteQueueHud : Window
{
    private DispatcherTimer? _autoCloseTimer;
    private bool _isFadingOut;

    public PasteQueueHud()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += (_, _) => _autoCloseTimer?.Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        var exStyle = NativeMethods.GetWindowLongPtr(helper.Handle, NativeMethods.GwlExStyle);
        var newExStyle = new IntPtr(exStyle.ToInt64() | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow);
        NativeMethods.SetWindowLongPtr(helper.Handle, NativeMethods.GwlExStyle, newExStyle);

        var screenWidth = SystemParameters.PrimaryScreenWidth;
        Left = (screenWidth - Width) / 2;
        Top = 16;
    }

    public void ShowStep(int current, int total, string preview)
    {
        _autoCloseTimer?.Stop();

        string normalizedPreview = string.IsNullOrWhiteSpace(preview)
            ? "[已就绪]"
            : preview.Replace("\r", " ").Replace("\n", " ").Trim();

        ApplyVisualState(
            geometryKey: "IconQueueGeometry",
            statusBrushKey: "AccentBrush",
            stepText: $"连粘 ({current}/{total})",
            previewText: normalizedPreview,
            hintText: "Ctrl+V 粘贴推进 · Esc 退出");

        if (!EnsureShownAnimated())
        {
            BounceStatusIcon();
        }
    }

    public void ShowCompleted(int total)
    {
        _autoCloseTimer?.Stop();

        ApplyVisualState(
            geometryKey: "IconCheckGeometry",
            statusBrushKey: "SuccessBrush",
            stepText: "完成",
            previewText: $"共 {total} 项内容已按序全部粘贴完毕",
            hintText: "已完成");

        if (!EnsureShownAnimated())
        {
            BounceStatusIcon();
        }

        ScheduleAutoClose(1500);
    }

    public void ShowCancelled()
    {
        _autoCloseTimer?.Stop();

        ApplyVisualState(
            geometryKey: "IconCloseGeometry",
            statusBrushKey: "DangerBrush",
            stepText: "已取消",
            previewText: "连粘流水线已中止退出",
            hintText: "已取消");

        if (!EnsureShownAnimated())
        {
            BounceStatusIcon();
        }

        ScheduleAutoClose(1100);
    }

    private void BounceStatusIcon()
    {
        MotionEngine.JellyBounce(
            HudIconScale,
            squashX: 1.24,
            squashY: 0.80,
            stiffness: 520,
            damping: 15);
    }

    private void ApplyVisualState(string geometryKey, string statusBrushKey, string stepText, string previewText, string hintText)
    {
        HudIconPath.SetResourceReference(ShapesPath.DataProperty, geometryKey);
        HudIconBadge.SetResourceReference(Border.BackgroundProperty, statusBrushKey);
        HudStepText.SetResourceReference(TextBlock.ForegroundProperty, statusBrushKey);
        HudCard.SetResourceReference(Border.BorderBrushProperty, statusBrushKey);

        HudStepText.Text = stepText;
        HudPreviewText.Text = previewText;
        HudHintText.Text = hintText;
    }

    private bool EnsureShownAnimated()
    {
        if (!IsVisible || _isFadingOut)
        {
            _isFadingOut = false;
            if (!IsVisible)
            {
                HudOuterRim.Opacity = 0;
                Show();
            }

            MotionEngine.JellyPopIn(
                HudOuterRim,
                HudTranslate,
                HudScale,
                fromY: 20,
                fromScaleX: 0.84,
                fromScaleY: 0.76,
                stiffness: 420,
                damping: 18,
                initialScaleYVelocity: 1.8);
            return true;
        }

        return false;
    }

    private void ScheduleAutoClose(int delayMs)
    {
        _autoCloseTimer?.Stop();
        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer?.Stop();
            FadeOutAndHide();
        };
        _autoCloseTimer.Start();
    }

    private void FadeOutAndHide()
    {
        _isFadingOut = true;
        MotionEngine.SpringPopOut(
            HudOuterRim,
            HudTranslate,
            HudScale,
            onCompleted: () =>
            {
                if (_isFadingOut)
                {
                    _isFadingOut = false;
                    Hide();
                }
            });
    }
}
