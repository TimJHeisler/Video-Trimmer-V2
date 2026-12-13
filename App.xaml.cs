using Microsoft.Maui;
using Microsoft.Maui.Controls;

namespace VideoTrimmerMaui;

public partial class App : Application
{
    private Window? mainWindow;

    public App()
    {
        InitializeComponent();
        UserAppTheme = Preferences.Default.Get("DarkMode", true) ? AppTheme.Dark : AppTheme.Light;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        if (mainWindow is not null)
            return mainWindow;

        var page = new MainPage();
        var window = new Window(page)
        {
            Title = "Video Trimmer",
            MinimumWidth = 640,
            MinimumHeight = 480
        };
        mainWindow = window;
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window native) return;
            var appWindow = native.AppWindow;
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(appWindow.Id,
                Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
            double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(native)) / 96.0;
            int width = Math.Min((int)Math.Round(1280 * scale), area.Width);
            int height = Math.Min((int)Math.Round(840 * scale), area.Height);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        };
        window.Destroying += (_, _) => (window.Page as MainPage)?.Shutdown();
        return window;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
