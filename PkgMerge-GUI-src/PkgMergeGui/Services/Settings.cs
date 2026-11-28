using System.Text.Json;
using PkgMergeGui;

namespace PkgMergeGui.Services;

public sealed class AppSettings
{
    public string Theme { get; set; } = "auto";              // "dark" | "light" | "auto"
    public bool TelemetryEnabled { get; set; } = true;        // see the Telemetry class for exactly what this sends
    public bool AutoUpdateEnabled { get; set; } = true;
    public string InstallId { get; set; } = Guid.NewGuid().ToString("N");
    public string? LastBasePath { get; set; }
    public string? LastUpdatePath { get; set; }
    public string? LastOutputDir { get; set; }
    public bool FirstRunGuideShown { get; set; } = false;

    static readonly object gate = new();
    static string Path() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create),
        "PkgMergeGui", "settings.json");

    public static AppSettings Load()
    {
        lock (gate)
        {
            try
            {
                var p = Path();
                if (File.Exists(p))
                {
                    var s = JsonSerializer.Deserialize(File.ReadAllText(p), AppJsonContext.Default.AppSettings);
                    if (s != null) return s;
                }
            }
            catch { /* corrupt or unreadable settings: fall back to defaults rather than crash the app */ }
            var fresh = new AppSettings();
            fresh.Save();
            return fresh;
        }
    }

    public void Save()
    {
        lock (gate)
        {
            try
            {
                var p = Path();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
                var tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, AppJsonContext.Default.AppSettings));
                File.Move(tmp, p, overwrite: true);   // atomic on both Windows and Linux for same-volume renames
            }
            catch { /* saving settings must never crash the app; worst case a preference resets next launch */ }
        }
    }
}
