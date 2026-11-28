using System.Diagnostics;

namespace PkgMergeGui.Services;

/// <summary>
/// Opens the UI. There is no bundled browser engine here (keeps the app tiny and RAM-light), so this looks for a
/// Chromium-family browser already on the machine and launches it in "app mode" (--app=URL), which hides the
/// address bar and tabs so it reads as a normal desktop window, not a browser tab. If none is found, it falls back
/// to the OS's default browser (fully functional, just shows the normal browser chrome).
/// A real embedded webview (e.g. Microsoft.Web.WebView2 on Windows) is a drop-in upgrade later: this class is the
/// only place that would need to change, since everything else only talks to the HTTP server over loopback.
/// </summary>
static class WindowHost
{
    public static void Open(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows() && TryAppMode(WindowsCandidates(), url)) return;
            if (OperatingSystem.IsLinux() && TryAppMode(LinuxCandidates(), url)) return;
            if (OperatingSystem.IsMacOS() && TryAppMode(MacCandidates(), url)) return;
        }
        catch { /* fall through to the plain default-browser open below */ }
        OpenInDefaultBrowser(url);
    }

    static bool TryAppMode(IEnumerable<string> candidates, string url)
    {
        foreach (var exe in candidates)
        {
            if (!LooksLikeAnExecutablePath(exe)) continue;
            try
            {
                var psi = new ProcessStartInfo(exe, $"--app={url} --window-size=1040,760 --disable-extensions --no-first-run")
                { UseShellExecute = false };
                Process.Start(psi);
                return true;
            }
            catch { /* try the next candidate */ }
        }
        return false;
    }

    static bool LooksLikeAnExecutablePath(string exe) => OperatingSystem.IsWindows() ? File.Exists(exe) : Which(exe) != null;

    static string? Which(string prog)
    {
        try
        {
            var psi = new ProcessStartInfo("which", prog) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi); var outp = p!.StandardOutput.ReadToEnd().Trim(); p.WaitForExit(2000);
            return outp.Length > 0 ? outp : null;
        }
        catch { return null; }
    }

    static IEnumerable<string> WindowsCandidates()
    {
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(pf86, "Microsoft\\Edge\\Application\\msedge.exe");
        yield return Path.Combine(pf, "Microsoft\\Edge\\Application\\msedge.exe");
        yield return Path.Combine(pf, "Google\\Chrome\\Application\\chrome.exe");
        yield return Path.Combine(pf86, "Google\\Chrome\\Application\\chrome.exe");
        yield return Path.Combine(local, "Google\\Chrome\\Application\\chrome.exe");
        yield return Path.Combine(pf, "BraveSoftware\\Brave-Browser\\Application\\brave.exe");
        yield return Path.Combine(local, "BraveSoftware\\Brave-Browser\\Application\\brave.exe");
    }
    static IEnumerable<string> LinuxCandidates() =>
        new[] { "microsoft-edge", "microsoft-edge-stable", "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "brave-browser" };
    static IEnumerable<string> MacCandidates() => new[]
    {
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/Applications/Brave Browser.app/Contents/MacOS/Brave Browser",
    };

    static void OpenInDefaultBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsLinux()) Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
            else if (OperatingSystem.IsMacOS()) Process.Start(new ProcessStartInfo("open", url) { UseShellExecute = false });
        }
        catch { /* the user can still type the URL printed to the console into any browser */ }
        Console.WriteLine("PkgMerge is running. If a window did not open, go to: " + url);
    }
}
