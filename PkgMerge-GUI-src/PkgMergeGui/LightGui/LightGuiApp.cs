#nullable enable
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Simple;
using PkgMergeGui.LightGui;
using PkgMergeGui.Services;
using PkgMergeGui.ViewModel;

namespace PkgMergeGui.LightGui;

internal static class LightGuiApp
{
    public static int Run(AppSettings settings, string version)
    {
        try
        {
            RetroApplication.Settings = settings;
            RetroApplication.Version = version;
            AppBuilder.Configure<RetroApplication>()
                .UsePlatformDetect()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Native GUI could not start: " + ex.Message);
            return 1;
        }
    }
}

internal sealed class RetroApplication : Application
{
    public static AppSettings Settings { get; set; } = null!;
    public static string Version { get; set; } = "";

    public override void Initialize()
    {
        // The window draws its own colours, but every control still needs a base template to build on.
        // Without a theme, buttons / text boxes / check boxes have no visual template at all.
        Styles.Add(new SimpleTheme());
        // One look everywhere: ignore the OS dark/light switch so the palette is always the designed one.
        RequestedThemeVariant = ThemeVariant.Light;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow { DataContext = new MainViewModel(Settings) };
        base.OnFrameworkInitializationCompleted();
    }
}
