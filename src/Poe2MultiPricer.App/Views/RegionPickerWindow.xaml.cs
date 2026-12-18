using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.App.Views;

/// <summary>
/// Full-screen translucent manual region picker that returns physical screen pixel coordinates.
/// </summary>
public partial class RegionPickerWindow : Window
{
    private Point _startDip;
    private bool _dragging;

    public PixelRect? SelectedScreenPixels { get; private set; }

    public RegionPickerWindow(string label)
    {
        InitializeComponent();
        PromptText.Text = $"Drag to select {label} region. Press Esc to cancel.";

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SelectedScreenPixels = null;
                DialogResult = false;
                Close();
            }
        };
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _startDip = e.GetPosition(PickerCanvas);
        Canvas.SetLeft(SelectionRect, _startDip.X);
        Canvas.SetTop(SelectionRect, _startDip.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        SelectionRect.Visibility = Visibility.Visible;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var cur = e.GetPosition(PickerCanvas);
        var x = Math.Min(_startDip.X, cur.X);
        var y = Math.Min(_startDip.Y, cur.Y);
        var w = Math.Abs(cur.X - _startDip.X);
        var h = Math.Abs(cur.Y - _startDip.Y);
        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        var cur = e.GetPosition(PickerCanvas);
        var dipX = Math.Min(_startDip.X, cur.X) + Left;
        var dipY = Math.Min(_startDip.Y, cur.Y) + Top;
        var dipW = Math.Abs(cur.X - _startDip.X);
        var dipH = Math.Abs(cur.Y - _startDip.Y);

        var dpi = VisualTreeHelper.GetDpi(this);
        var rect = new PixelRect(
            (int)Math.Round(dipX * dpi.DpiScaleX),
            (int)Math.Round(dipY * dpi.DpiScaleY),
            (int)Math.Round(dipW * dpi.DpiScaleX),
            (int)Math.Round(dipH * dpi.DpiScaleY));

        if (rect.Width >= 24 && rect.Height >= 24)
        {
            SelectedScreenPixels = rect;
            DialogResult = true;
        }
        else
        {
            DialogResult = false;
        }
        Close();
    }
}
