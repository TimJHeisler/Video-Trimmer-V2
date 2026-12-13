using Microsoft.Maui;
using Microsoft.Maui.Hosting;
using Microsoft.Windows.AppLifecycle;

namespace VideoTrimmerMaui.WinUI;

public partial class App : MauiWinUIApplication
{
    private bool launched;

    public App()
    {
        UnhandledException += (_, args) =>
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoTrimmerMaui");
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, "errors.log"), $"{DateTime.Now:O}\n{args.Exception}\n");
            }
            catch { }
        };
        InitializeComponent();
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (launched)
        {
            ActivateMainWindow();
            return;
        }
        launched = true;

        var instance = AppInstance.FindOrRegisterForKey("VideoTrimmerMaui");
        if (!instance.IsCurrent)
        {
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Environment.Exit(0);
            return;
        }

        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        instance.Activated += (_, _) => dispatcher.TryEnqueue(ActivateMainWindow);
        base.OnLaunched(args);
    }

    private static void ActivateMainWindow()
    {
        var window = Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault();
        if (window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
        {
            nativeWindow.AppWindow.Show();
            nativeWindow.Activate();
        }
    }
}
