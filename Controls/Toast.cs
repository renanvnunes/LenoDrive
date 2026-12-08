using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LenoDrive.Controls;

/// <summary>Aviso no canto da tela, usado no Windows (some sozinho ou ao clicar).</summary>
public static class Toast
{
    public static void Show(string title, string body) => Dispatcher.UIThread.Post(() =>
    {
        var window = new Window
        {
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            CanResize = false,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            Background = new SolidColorBrush(Color.Parse("#1D1D20")),
            Content = new StackPanel
            {
                Margin = new Thickness(16, 12),
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = FontWeight.Medium, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = body, FontSize = 12, Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap },
                },
            },
        };
        window.PointerPressed += (_, _) => window.Close();
        window.Opened += (_, _) =>
        {
            if (window.Screens.Primary is not { } screen) return;
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            window.Position = new PixelPoint(area.Right - (int)((window.Bounds.Width + 16) * scale),
                area.Bottom - (int)((window.Bounds.Height + 16) * scale));
        };
        window.Show();
        DispatcherTimer.RunOnce(window.Close, TimeSpan.FromSeconds(8));
    });
}
