using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using PkgMergeGui;

namespace PkgMergeGui.Services;

/// <summary>
/// Checks GitHub Releases for a newer PkgMergeGui build and applies it with no prompt (by design: this project
/// keeps users on a working, tested build automatically rather than leaving them stuck on an old one with a known
/// console-corrupting bug). It never touches anything until a download's SHA-256 has been checked against the
/// checksums published in the same release, and it never interrupts a merge that is in progress.
/// Release asset naming it expects (produced by the project's own release workflow):
///   PkgMergeGui-win-x64.zip, PkgMergeGui-linux-x64.zip, checksums.txt ("sha256<space(s)>filename" per line)
/// </summary>
static class Updater
{
    public static UpdaterStatus Status { get; } = new();
    static readonly HttpClient http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(8) }) { Timeout = TimeSpan.FromSeconds(25) };

    public static async Task RunBackgroundLoop(AppSettings settings, CancellationToken ct)
    {
        try { await Task.Delay(5000, ct); } catch { return; }
        try { await CheckAndStage(ct); } catch (Exception ex) { Status.LastError = Short(ex.Message); }

        if (Status.StagedDir == null) return;   // nothing to apply, or the check failed -- try again next launch
        if (!settings.AutoUpdateEnabled) return; // check always runs on boot; auto-install is optional

        // Never interrupt a running merge: wait for it to be idle before swapping files and relaunching.
        while (!ct.IsCancellationRequested)
        {
            if (MergeJob.Instance.Status != JobStatus.Running) { Apply(settings); return; }
            try { await Task.Delay(15000, ct); } catch { return; }
        }
    }

    static async Task CheckAndStage(CancellationToken ct)
    {
        Status.Checking = true;
        http.DefaultRequestHeaders.UserAgent.TryParseAdd("PkgMergeGui/" + Program.Version);
        http.DefaultRequestHeaders.Accept.TryParseAdd("application/vnd.github+json");

        var apiUrl = $"https://api.github.com/repos/{Program.UpdateOwnerRepo}/releases/latest";
        var json = await http.GetStringAsync(apiUrl, ct);
        var rel = JsonDocument.Parse(json).RootElement;
        var tag = (rel.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
        Status.Checking = false;

        if (!System.Version.TryParse(Pad(tag), out var latest) || !System.Version.TryParse(Pad(Program.Version), out var current) || latest <= current)
            return;   // up to date, or couldn't parse (treated the same: do nothing)

        string platformAsset = OperatingSystem.IsWindows() ? "PkgMergeGui-win-x64.zip"
                              : OperatingSystem.IsLinux() ? "PkgMergeGui-linux-x64.zip"
                              : OperatingSystem.IsMacOS() ? "PkgMergeGui-osx-x64.zip" : null!;
        if (platformAsset == null) return;

        string? zipUrl = null, sumsUrl = null;
        foreach (var a in rel.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            var dl = a.GetProperty("browser_download_url").GetString();
            if (name.Equals(platformAsset, StringComparison.OrdinalIgnoreCase)) zipUrl = dl;
            if (name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = dl;
        }
        if (zipUrl == null || sumsUrl == null) { Status.LastError = "release is missing an expected asset"; return; }

        var sums = await http.GetStringAsync(sumsUrl, ct);
        string? expectedHash = sums.Split('\n')
            .Select(l => l.Trim().Split(new[] { ' ', '\t', '*' }, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1].Equals(platformAsset, StringComparison.OrdinalIgnoreCase))?[0];
        if (expectedHash == null) { Status.LastError = "no checksum published for " + platformAsset; return; }

        var tmpZip = Path.Combine(Path.GetTempPath(), "pkgmergegui_update_" + tag + ".zip");
        await using (var fs = File.Create(tmpZip)) await (await http.GetStreamAsync(zipUrl, ct)).CopyToAsync(fs, ct);

        string actualHash;
        await using (var fs = File.OpenRead(tmpZip)) actualHash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            Status.LastError = "downloaded update failed its checksum check -- discarded, will try again next launch";
            try { File.Delete(tmpZip); } catch { }
            return;
        }

        var stageDir = Path.Combine(Path.GetTempPath(), "pkgmergegui_staged_" + tag);
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        System.IO.Compression.ZipFile.ExtractToDirectory(tmpZip, stageDir);
        try { File.Delete(tmpZip); } catch { }

        Status.AvailableVersion = tag;
        Status.StagedDir = stageDir;
    }

    static void Apply(AppSettings settings)
    {
        if (Status.StagedDir == null) return;
        Status.Applying = true;
        try
        {
            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var exeName = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(installDir, OperatingSystem.IsWindows() ? "PkgMergeGui.exe" : "PkgMergeGui");
            int pid = Environment.ProcessId;

            if (OperatingSystem.IsWindows())
            {
                var bat = Path.Combine(Path.GetTempPath(), "pkgmergegui_update.bat");
                File.WriteAllText(bat,
                    "@echo off\r\n" +
                    ":wait\r\n" +
                    "tasklist /fi \"PID eq " + pid + "\" | find \"" + pid + "\" >nul\r\n" +
                    "if not errorlevel 1 ( timeout /t 1 >nul & goto wait )\r\n" +
                    "xcopy /e /y /i \"" + Status.StagedDir + "\" \"" + installDir + "\" >nul\r\n" +
                    "rmdir /s /q \"" + Status.StagedDir + "\"\r\n" +
                    "start \"\" \"" + exeName + "\"\r\n" +
                    "del \"%~f0\"\r\n");
                Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            }
            else
            {
                var sh = Path.Combine(Path.GetTempPath(), "pkgmergegui_update.sh");
                File.WriteAllText(sh,
                    "#!/bin/sh\n" +
                    "while kill -0 " + pid + " 2>/dev/null; do sleep 1; done\n" +
                    "cp -rf \"" + Status.StagedDir + "\"/. \"" + installDir + "\"/\n" +
                    "rm -rf \"" + Status.StagedDir + "\"\n" +
                    "chmod +x \"" + exeName + "\" 2>/dev/null\n" +
                    "nohup \"" + exeName + "\" >/dev/null 2>&1 &\n" +
                    "rm -- \"$0\"\n");
                File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Process.Start(new ProcessStartInfo("/bin/sh", "\"" + sh + "\"") { UseShellExecute = false });
            }
            _ = Telemetry.Send(settings, "update_applying", Telemetry.Json(new UpdateApplyingTelemetry(Status.AvailableVersion)));
            Thread.Sleep(300);   // give the relaunch script a moment to start waiting on our PID before we exit
            Environment.Exit(0);
        }
        catch (Exception ex) { Status.LastError = Short(ex.Message); Status.Applying = false; }
    }

    static string Pad(string v)   // "1.2" -> "1.2.0.0" etc., so System.Version.TryParse never fails on a short tag
    {
        var parts = v.Split('.').Where(p => int.TryParse(p, out _)).ToList();
        while (parts.Count < 4) parts.Add("0");
        return string.Join('.', parts.Take(4));
    }
    static string Short(string s) => s.Length > 200 ? s[..200] : s;
}

public sealed class UpdaterStatus
{
    public bool Checking { get; set; }
    public bool Applying { get; set; }
    public string? AvailableVersion { get; set; }
    public string? StagedDir { get; set; }
    public string? LastError { get; set; }
}
