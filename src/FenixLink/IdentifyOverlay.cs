using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FenixLink.Capture;

namespace FenixLink;

/// <summary>Affiche brièvement le numéro de l'écran sélectionné, au centre de cet écran.</summary>
internal static class IdentifyOverlay
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const int Size = 200;

    public static void Flash(DisplayInfo display)
    {
        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            Width = Size,
            Height = Size,
            Left = -10000,
            Top = -10000,
            Content = new Border
            {
                CornerRadius = new CornerRadius(28),
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x11, 0x11, 0x15)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0x28)),
                BorderThickness = new Thickness(2),
                Child = new TextBlock
                {
                    Text = display.Index.ToString(),
                    FontSize = 104,
                    FontWeight = FontWeights.Bold,
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEC)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            var dpi = VisualTreeHelper.GetDpi(w);
            int pw = (int)(Size * dpi.DpiScaleX), ph = (int)(Size * dpi.DpiScaleY);
            SetWindowPos(hwnd, HWND_TOPMOST, display.Left + (display.Width - pw) / 2,
                display.Top + (display.Height - ph) / 2, pw, ph, SWP_NOACTIVATE);
        };
        w.Show();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) => { timer.Stop(); w.Close(); };
        timer.Start();
    }
}
