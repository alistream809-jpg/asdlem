using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WF = System.Windows.Forms;

namespace Blackframe
{
    /// <summary>Full-monitor overlay for drag-selecting a capture region (excluded from capture itself).</summary>
    public class RegionSelector : Window
    {
        readonly WF.Screen scr;
        readonly Canvas cv = new();
        readonly System.Windows.Shapes.Rectangle rect = new();
        readonly TextBlock lbl = new();
        Point p0; bool drag;
        public int RX, RY, RW, RH;
        public bool Ok;

        public RegionSelector(WF.Screen s)
        {
            scr = s;
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Topmost = true; ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize; Cursor = Cursors.Cross;
            WindowStartupLocation = WindowStartupLocation.Manual; Left = 0; Top = 0; Width = 200; Height = 200;
            Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
            Content = cv;
            rect.Stroke = Brushes.White; rect.StrokeThickness = 2;
            rect.Fill = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)); rect.Visibility = Visibility.Collapsed;
            cv.Children.Add(rect);
            lbl.Foreground = Brushes.White; lbl.Background = Brushes.Black; lbl.Padding = new Thickness(8, 3, 8, 3);
            lbl.FontSize = 14; lbl.Visibility = Visibility.Collapsed; cv.Children.Add(lbl);
            cv.Children.Add(new TextBlock { Text = "Drag to select an area  ·  Esc to cancel", Foreground = Brushes.White, FontSize = 20, Margin = new Thickness(36) });

            Loaded += (a, b) =>
            {
                var h = new WindowInteropHelper(this).Handle;
                Native.SetWindowPos(h, new IntPtr(-1), scr.Bounds.X, scr.Bounds.Y, scr.Bounds.Width, scr.Bounds.Height, 0x0040);
                Native.SetWindowDisplayAffinity(h, 0x11);
                Activate(); Focus();
            };
            KeyDown += (a, e) => { if (e.Key == Key.Escape) Close(); };
            MouseLeftButtonDown += (a, e) => { p0 = e.GetPosition(cv); drag = true; CaptureMouse(); rect.Visibility = Visibility.Visible; lbl.Visibility = Visibility.Visible; };
            MouseMove += (a, e) =>
            {
                if (!drag) return;
                var p = e.GetPosition(cv);
                double x = Math.Min(p.X, p0.X), y = Math.Min(p.Y, p0.Y), w = Math.Abs(p.X - p0.X), h = Math.Abs(p.Y - p0.Y);
                Canvas.SetLeft(rect, x); Canvas.SetTop(rect, y); rect.Width = w; rect.Height = h;
                double sc = VisualTreeHelper.GetDpi(this).DpiScaleX;
                lbl.Text = $"{(int)(w * sc)} × {(int)(h * sc)}";
                Canvas.SetLeft(lbl, x); Canvas.SetTop(lbl, Math.Max(0, y - 30));
            };
            MouseLeftButtonUp += (a, e) =>
            {
                if (!drag) return;
                drag = false; ReleaseMouseCapture();
                var p = e.GetPosition(cv);
                var dpi = VisualTreeHelper.GetDpi(this);
                int x = (int)(Math.Min(p.X, p0.X) * dpi.DpiScaleX), y = (int)(Math.Min(p.Y, p0.Y) * dpi.DpiScaleY);
                int w = (int)(Math.Abs(p.X - p0.X) * dpi.DpiScaleX), h = (int)(Math.Abs(p.Y - p0.Y) * dpi.DpiScaleY);
                x = Math.Clamp(x, 0, scr.Bounds.Width - 2); y = Math.Clamp(y, 0, scr.Bounds.Height - 2);
                w = Math.Min(w, scr.Bounds.Width - x) & ~1; h = Math.Min(h, scr.Bounds.Height - y) & ~1;
                if (w >= 64 && h >= 64) { RX = x & ~1; RY = y & ~1; RW = w; RH = h; Ok = true; }
                Close();
            };
        }
    }
}
