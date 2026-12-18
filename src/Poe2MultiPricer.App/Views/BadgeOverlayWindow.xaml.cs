using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Poe2MultiPricer.Core.Dpi;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.App.Views;

/// <summary>
/// Transparent, click-through, non-activating topmost desktop overlay window.
/// Never draws into the game process. Auto-hides on timer without triggering any capture.
/// </summary>
public partial class BadgeOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly DispatcherTimer _autoHideTimer;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public BadgeOverlayWindow()
    {
        InitializeComponent();
        _autoHideTimer = new DispatcherTimer();
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            HideOverlay();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
    }

    public void ShowBadges(
        ScanResult result,
        PixelRect captureRegionScreenPixels,
        int autoHideSeconds)
    {
        _autoHideTimer.Stop();
        OverlayCanvas.Children.Clear();

        var dpi = VisualTreeHelper.GetDpi(this);
        var regionDip = CoordinateMapper.ScreenPixelToDip(captureRegionScreenPixels, dpi.DpiScaleX, dpi.DpiScaleY);

        Left = regionDip.Left;
        Top = regionDip.Top;
        Width = Math.Max(120, regionDip.Width + 160);
        Height = Math.Max(48, regionDip.Height + 28);

        if (result.Badges.Count == 0)
        {
            var statusBanner = CreatePill(result.StatusMessage, isWarning: true);
            Canvas.SetLeft(statusBanner, 4);
            Canvas.SetTop(statusBanner, 4);
            OverlayCanvas.Children.Add(statusBanner);
        }
        else
        {
            foreach (var badge in result.Badges)
            {
                var itemDip = CoordinateMapper.ScreenPixelToDip(badge.LocalBounds, dpi.DpiScaleX, dpi.DpiScaleY);

                // Outline box
                var outline = new Border
                {
                    Width = Math.Max(8, itemDip.Width),
                    Height = Math.Max(8, itemDip.Height),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(200, 240, 198, 86)),
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(2),
                    Background = new SolidColorBrush(Color.FromArgb(18, 240, 198, 86))
                };
                Canvas.SetLeft(outline, itemDip.Left);
                Canvas.SetTop(outline, itemDip.Top);
                OverlayCanvas.Children.Add(outline);

                var pill = CreatePill(badge.DisplayText, isWarning: badge.Quote.IsStale);
                if (result.DetectedPanel == PanelKind.ExpeditionRuneshape)
                {
                    Canvas.SetLeft(pill, itemDip.Left + itemDip.Width + 8);
                    Canvas.SetTop(pill, Math.Max(0, itemDip.Top + (itemDip.Height - 20) / 2));
                }
                else
                {
                    Canvas.SetLeft(pill, itemDip.Left);
                    Canvas.SetTop(pill, Math.Max(0, itemDip.Top + itemDip.Height - 20));
                }
                OverlayCanvas.Children.Add(pill);
            }
        }

        Show();

        if (autoHideSeconds > 0)
        {
            _autoHideTimer.Interval = TimeSpan.FromSeconds(autoHideSeconds);
            _autoHideTimer.Start();
        }
    }

    public void HideOverlay()
    {
        _autoHideTimer.Stop();
        OverlayCanvas.Children.Clear();
        Hide();
    }

    private static Border CreatePill(string text, bool isWarning)
    {
        var borderColor = isWarning
            ? Color.FromRgb(230, 145, 56)
            : Color.FromRgb(240, 198, 86);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 20, 22, 28)),
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 5, 1),
            Child = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(Color.FromRgb(250, 236, 178)),
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            }
        };
    }
}
