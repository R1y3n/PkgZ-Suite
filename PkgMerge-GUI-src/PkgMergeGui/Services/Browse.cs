using System.Diagnostics;

namespace PkgMergeGui.Services;

public static class Browse
{
    /// <summary>Tries the operating system's own file/folder picker. Returns null if none is available or the user cancelled.</summary>
    public static (bool available, string? path) NativePick(string kind /* "pkg" or "folder" */)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return RunAndReadLine(WindowsDialog(kind));
            if (OperatingSystem.IsLinux())
            {
                if (Which("zenity") != null) return RunAndReadLine(ZenityDialog(kind));
                if (Which("kdialog") != null) return RunAndReadLine(KdialogDialog(kind));
                return (false, null);
            }
            if (OperatingSystem.IsMacOS()) return RunAndReadLine(OsaScriptDialog(kind));
        }
        catch { /* any failure here just means: use the in-app browser instead */ }
        return (false, null);
    }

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

    static (bool, string?) RunAndReadLine(ProcessStartInfo psi)
    {
        using var p = Process.Start(psi);
        if (p == null) return (false, null);
        var line = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(120000);
        return (true, line.Length > 0 ? line : null);   // available=true (the tool ran); path=null means the user cancelled
    }

    static ProcessStartInfo WindowsDialog(string kind)
    {
        string script = kind == "folder"
            ? "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.FolderBrowserDialog; $f.Description = 'Choose where to save the merged package'; if ($f.ShowDialog() -eq 'OK') { Write-Output $f.SelectedPath }"
            : "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.OpenFileDialog; $f.Filter = 'PS4 package (*.pkg)|*.pkg|All files (*.*)|*.*'; $f.Title = 'Choose a PS4 .pkg file'; if ($f.ShowDialog() -eq 'OK') { Write-Output $f.FileName }";
        return new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -STA -WindowStyle Hidden -Command \"" + script.Replace("\"", "\\\"") + "\"")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    }
    static ProcessStartInfo ZenityDialog(string kind) => kind == "folder"
        ? new ProcessStartInfo("zenity", "--file-selection --directory --title=\"Choose where to save the merged package\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("zenity", "--file-selection --title=\"Choose a PS4 .pkg file\" --file-filter=\"PS4 packages | *.pkg\" --file-filter=\"All files | *\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    static ProcessStartInfo KdialogDialog(string kind) => kind == "folder"
        ? new ProcessStartInfo("kdialog", "--getexistingdirectory .") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("kdialog", "--getopenfilename . \"*.pkg|PS4 packages\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
    static ProcessStartInfo OsaScriptDialog(string kind) => kind == "folder"
        ? new ProcessStartInfo("osascript", "-e \"POSIX path of (choose folder with prompt \\\"Choose where to save the merged package\\\")\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("osascript", "-e \"POSIX path of (choose file with prompt \\\"Choose a PS4 .pkg file\\\")\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };

    public sealed record Entry(string Name, bool IsDir, long Size, bool IsPkg);
    public sealed record Listing(bool Ok, string? Error, string Path, string? Parent, List<Entry> Entries);

    /// <summary>Server-side directory listing for the in-app file browser (the fallback that always works, no OS dependency).</summary>
    public static Listing List(string? path, bool pkgOnly)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            // starting points: the user's home folder, plus every drive/mount root
            var entries = new List<Entry>();
            try { entries.Add(new Entry(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true, 0, false)); } catch { }
            foreach (var d in DriveInfo.GetDrives())
            {
                try { if (d.IsReady) entries.Add(new Entry(d.RootDirectory.FullName, true, 0, false)); } catch { }
            }
            return new Listing(true, null, "", null, entries);
        }
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) return new Listing(false, "That folder no longer exists.", path, null, new());
            var entries = new List<Entry>();
            foreach (var d in SafeEnumerate(() => Directory.GetDirectories(full)))
                entries.Add(new Entry(Path.GetFileName(d), true, 0, false));
            if (!pkgOnly || true)   // files are only listed when picking a .pkg; the folder picker UI simply won't show the "pick this file" option for them
                foreach (var f in SafeEnumerate(() => Directory.GetFiles(full)))
                {
                    bool isPkg = f.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase);
                    if (pkgOnly && !isPkg) continue;
                    long size = 0; try { size = new FileInfo(f).Length; } catch { }
                    entries.Add(new Entry(Path.GetFileName(f), false, size, isPkg));
                }
            entries.Sort((a, b) => a.IsDir != b.IsDir ? b.IsDir.CompareTo(a.IsDir) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var parent = Directory.GetParent(full)?.FullName;
            return new Listing(true, null, full, parent, entries);
        }
        catch (UnauthorizedAccessException) { return new Listing(false, "You don't have permission to open that folder.", path, null, new()); }
        catch (Exception ex) { return new Listing(false, ex.Message, path, null, new()); }
    }

    static IEnumerable<string> SafeEnumerate(Func<string[]> f)
    {
        try { return f(); } catch { return Array.Empty<string>(); }
    }
}
