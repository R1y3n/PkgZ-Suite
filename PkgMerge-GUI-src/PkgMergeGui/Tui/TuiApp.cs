#nullable enable
using System.Diagnostics;
using System.Text;
using PkgMergeGui.Services;

namespace PkgMergeGui.Tui;

/// <summary>
/// Resize-safe, browser-free interface. It polls MergeJob instead of subscribing to HTTP/SSE, so it allocates no server,
/// sockets, or DOM. Every frame is rebuilt from the current settings and written from row 0; a resize simply changes
/// Width/Height on the next poll and produces a new frame, so there is no stale cursor state to corrupt.
/// </summary>
internal sealed class TuiApp
{
    enum Screen { Setup, Preflight, Merge, Result }

    readonly AppSettings settings;
    readonly string version;
    readonly TuiRenderer renderer;

    readonly string[] fields = new string[3];
    bool pkgz = true;
    bool recompress = true;

    string status = "Ready. Press P to check the files, or S to merge.";
    bool statusBad;
    PreflightResult? preflight;

    Screen screen = Screen.Setup;
    int editing = -1;
    readonly StringBuilder editText = new();
    string editOriginal = "";
    Task<PreflightResult>? preflightTask;
    bool help;
    bool quit;
    bool quitAfterMerge;
    bool restartWeb;
    bool oldControlC;

    public bool RestartInWebMode => restartWeb;

    public TuiApp(AppSettings settings, string version)
    {
        this.settings = settings;
        this.version = version;
        fields[0] = settings.LastBasePath ?? "";
        fields[1] = settings.LastUpdatePath ?? "";
        fields[2] = settings.LastOutputDir ?? "";
        renderer = new TuiRenderer();
    }

    public int Run()
    {
        try
        {
            try { oldControlC = Console.TreatControlCAsInput = true; } catch { }
            Console.CancelKeyPress += OnCancelKey;
            Render(true);
            while (!quit)
            {
                ConsoleKeyInfo? key = ReadKeyIfAvailable();
                if (key.HasValue) HandleKey(key.Value);
                Update();
                Render(false);
                Thread.Sleep(80);   // low CPU, and frequent enough that a resize is repainted almost immediately
            }
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                renderer.Draw(new List<TuiLine>
                {
                    Line("FPKGZ // FATAL", TuiColor.Bad),
                    Line(Clean(ex.Message), TuiColor.Default),
                }, true);
                Thread.Sleep(2500);
            }
            catch { }
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKey;
            try { Console.TreatControlCAsInput = oldControlC; } catch { }
            renderer.Dispose();
        }
    }

    void OnCancelKey(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        quit = true;
    }

    static ConsoleKeyInfo? ReadKeyIfAvailable()
    {
        try { return Console.KeyAvailable ? Console.ReadKey(intercept: true) : null; }
        catch { return null; }
    }

    void Update()
    {
        if (screen == Screen.Preflight && preflightTask != null && preflightTask.IsCompleted)
        {
            try
            {
                preflight = preflightTask.GetAwaiter().GetResult();
                status = preflight.Ok ? "Preflight passed. Press S to merge." : "Preflight failed: " + preflight.Error;
                statusBad = !preflight.Ok;
            }
            catch (Exception ex)
            {
                preflight = null;
                status = "Preflight could not run: " + ex.Message;
                statusBad = true;
            }
            preflightTask = null;
            screen = Screen.Setup;
            Render(true);
        }
        else if (screen == Screen.Merge &&
                 (MergeJob.Instance.Status == JobStatus.Done || MergeJob.Instance.Status == JobStatus.Failed))
        {
            screen = Screen.Result;
            if (quitAfterMerge) quit = true;
            Render(true);
        }
    }

    void HandleKey(ConsoleKeyInfo key)
    {
        bool ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
        if (ctrl && key.Key == ConsoleKey.C) { quit = true; return; }

        if (screen == Screen.Merge)
        {
            if (key.Key == ConsoleKey.C || key.Key == ConsoleKey.Q)
            {
                if (MergeJob.Instance.Cancel()) { status = "Stop requested; finishing the current block safely."; statusBad = false; }
                if (key.Key == ConsoleKey.Q) quitAfterMerge = true;
            }
            return;
        }

        if (screen == Screen.Result)
        {
            if (key.Key == ConsoleKey.O) OpenResultFolder();
            else { screen = Screen.Setup; Render(true); }
            return;
        }

        if (screen == Screen.Preflight)
        {
            if (key.Key == ConsoleKey.Escape) { quit = true; }
            return;
        }

        if (editing >= 0) { HandleEditKey(key); return; }

        if (key.KeyChar == '?') { help = !help; return; }

        switch (key.Key)
        {
            case ConsoleKey.D1:
            case ConsoleKey.NumPad1: BeginEdit(0); break;
            case ConsoleKey.D2:
            case ConsoleKey.NumPad2: BeginEdit(1); break;
            case ConsoleKey.D3:
            case ConsoleKey.NumPad3: BeginEdit(2); break;
            case ConsoleKey.F:
                pkgz = !pkgz;
                MarkDirty("Output format: " + (pkgz ? ".pkgz (compressed)" : ".pkg (classic)"));
                break;
            case ConsoleKey.R:
                recompress = !recompress;
                MarkDirty("Recompress data: " + (recompress ? "ON" : "OFF"));
                break;
            case ConsoleKey.P: StartPreflight(); break;
            case ConsoleKey.S: StartMerge(); break;
            case ConsoleKey.O: OpenPath(fields[2]); break;
            case ConsoleKey.H: help = !help; break;
            case ConsoleKey.W: restartWeb = true; quit = true; break;
            case ConsoleKey.Escape:
            case ConsoleKey.Q: quit = true; break;
        }
    }

    void MarkDirty(string message)
    {
        preflight = null;
        status = message + " - press P to re-check.";
        statusBad = false;
        Render(true);
    }

    void BeginEdit(int index)
    {
        editing = index;
        editOriginal = fields[index];
        editText.Clear();
        editText.Append(editOriginal);
        status = "Editing " + FieldName(index) + ". Enter = save, Esc = cancel.";
        statusBad = false;
        if (!renderer.Ansi)
            renderer.Echo("\n" + FieldName(index).ToUpperInvariant() + " > " + editOriginal);
        Render(true);
    }

    void HandleEditKey(ConsoleKeyInfo key)
    {
        switch (key.Key)
        {
            case ConsoleKey.Enter:
            {
                int done = editing;
                fields[done] = editText.ToString();
                editing = -1;
                MarkDirty(FieldName(done) + " updated.");
                if (!renderer.Ansi) renderer.Echo("\n");
                return;
            }
            case ConsoleKey.Escape:
                editing = -1;
                status = "Edit cancelled.";
                statusBad = false;
                if (!renderer.Ansi) renderer.Echo("\n");
                Render(true);
                return;
            case ConsoleKey.Backspace:
                if (editText.Length > 0)
                {
                    editText.Length--;
                    if (!renderer.Ansi) renderer.Echo("\b \b");
                }
                break;
            default:
                if (!char.IsControl(key.KeyChar))
                {
                    editText.Append(key.KeyChar);
                    if (!renderer.Ansi) renderer.Echo(key.KeyChar.ToString());
                }
                break;
        }
        if (renderer.Ansi) Render(true);
    }

    static string FieldName(int i) => i switch { 0 => "base pkg", 1 => "update pkg", _ => "output dir" };

    void StartPreflight()
    {
        if (!Validate(out string why)) { Fail(why); return; }
        SavePaths();
        status = "Checking both packages...";
        statusBad = false;
        screen = Screen.Preflight;
        preflightTask = Task.Run(() => Preflight.Run(fields[0], fields[1], fields[2], pkgz));
        Render(true);
    }

    void StartMerge()
    {
        if (MergeJob.Instance.Status == JobStatus.Running) { Fail("A merge is already running."); return; }
        if (!Validate(out string why)) { Fail(why); return; }
        SavePaths();
        if (preflight == null || !preflight.Ok)
            status = "Starting without a successful preflight; the engine will report any problem.";
        else
            status = "";
        statusBad = false;
        bool started = MergeJob.Instance.Start(settings, fields[0], fields[1], fields[2], recompress, verify: false, pkgz: pkgz);
        if (!started) { Fail("The merge could not be started."); return; }
        screen = Screen.Merge;
        Render(true);
    }

    void SavePaths()
    {
        settings.LastBasePath = fields[0];
        settings.LastUpdatePath = fields[1];
        settings.LastOutputDir = fields[2];
        settings.Save();
    }

    bool Validate(out string why)
    {
        why = "";
        if (string.IsNullOrWhiteSpace(fields[0])) { why = "Enter the base game .pkg path (press 1)."; return false; }
        if (!File.Exists(fields[0])) { why = "Base game file not found: " + fields[0]; return false; }
        if (string.IsNullOrWhiteSpace(fields[1])) { why = "Enter the update .pkg path (press 2)."; return false; }
        if (!File.Exists(fields[1])) { why = "Update file not found: " + fields[1]; return false; }
        if (string.IsNullOrWhiteSpace(fields[2])) { why = "Enter an output folder (press 3)."; return false; }
        try { Directory.CreateDirectory(fields[2]); }
        catch (Exception ex) { why = "Cannot use that output folder: " + ex.Message; return false; }
        return true;
    }

    void Fail(string message) { status = message; statusBad = true; Render(true); }

    void Render(bool force)
    {
        switch (screen)
        {
            case Screen.Preflight: renderer.Draw(RenderPreflight(), force); break;
            case Screen.Merge: renderer.Draw(RenderMerge(), force); break;
            case Screen.Result: renderer.Draw(RenderResult(), force); break;
            default: renderer.Draw(RenderSetup(), force); break;
        }
    }

    List<TuiLine> RenderSetup()
    {
        renderer.RefreshSize();
        var lines = new List<TuiLine>();
        AddHeader(lines, "MERGE CONSOLE");
        lines.Add(Field(0, "BASE PKG", fields[0]));
        lines.Add(Field(1, "UPDATE PKG", fields[1]));
        lines.Add(Field(2, "OUTPUT DIR", fields[2]));
        lines.Add(new TuiLine()
            .Add("FORMAT   ", TuiColor.Muted)
            .Add(" [F] .pkgz " + (pkgz ? "<" : " ") + "   .pkg " + (!pkgz ? "<" : " "), pkgz ? TuiColor.Good : TuiColor.Accent)
            .Add("   RECOMPRESS [R] " + (recompress ? "ON" : "OFF"), recompress ? TuiColor.Good : TuiColor.Warn));
        lines.Add(Border());

        if (preflight == null)
            lines.Add(new TuiLine().Add("PREFLIGHT  not checked yet - press P", TuiColor.Muted));
        else if (!preflight.Ok)
            lines.Add(new TuiLine().Add("PREFLIGHT  " + Clean(preflight.Error ?? "failed"), TuiColor.Bad));
        else
        {
            lines.Add(new TuiLine()
                .Add("PREFLIGHT  ", TuiColor.Muted)
                .Add(preflight.ContentId, TuiColor.Good)
                .Add("  cat=" + preflight.Category + "  app=" + preflight.AppVer, TuiColor.Default));
            lines.Add(new TuiLine()
                .Add("  output ", TuiColor.Muted).Add(FormatBytes(preflight.OutputBytes), TuiColor.Default)
                .Add("   free ", TuiColor.Muted).Add(FormatBytes(preflight.FreeBytes), TuiColor.Default)
                .Add("   space ", TuiColor.Muted)
                .Add(preflight.SpaceOk ? "OK" : "LOW", preflight.SpaceOk ? TuiColor.Good : TuiColor.Bad));
            lines.Add(new TuiLine()
                .Add("  files ", TuiColor.Muted)
                .Add($"kept {preflight.FilesKept}  overridden {preflight.FilesOverridden}  added {preflight.FilesAdded}", TuiColor.Default)
                .Add("   est ", TuiColor.Muted).Add(preflight.EstimatedSeconds.ToString("F0") + "s", TuiColor.Default));
            if (!string.IsNullOrWhiteSpace(preflight.SwapWarning))
                AddWrapped(lines, "  WARN  ", "         ", preflight.SwapWarning, TuiColor.Warn, 2);
        }
        lines.Add(Border());

        AddWrapped(lines, "STATUS  ", "        ", status, statusBad ? TuiColor.Bad : TuiColor.Good, 3);
        if (help)
        {
            lines.Add(new TuiLine().Add("EDIT  [1] base  [2] update  [3] output  Enter save  Esc cancel", TuiColor.Muted));
            lines.Add(new TuiLine().Add("BUILD [F] format  [R] recompress  [P] preflight  [S] start  [O] open folder", TuiColor.Muted));
            lines.Add(new TuiLine().Add("EXIT  [W] browser mode  [Q] quit   (Ctrl+C always quits)", TuiColor.Muted));
        }
        else
        {
            lines.Add(new TuiLine().Add("KEYS  1/2/3 edit  F format  R recompress  P check  S start  O open  W web  H help  Q quit", TuiColor.Muted));
        }
        lines.Add(Border());
        return lines;
    }

    List<TuiLine> RenderPreflight()
    {
        renderer.RefreshSize();
        var lines = new List<TuiLine>();
        AddHeader(lines, "PREFLIGHT");
        string spin = new[] { "|", "/", "-", "\\" }[(Environment.TickCount / 220) & 3];
        lines.Add(new TuiLine().Add("  " + spin + "  Reading package headers and planning the merge...", TuiColor.Accent));
        lines.Add(Border());
        lines.Add(Field(0, "BASE PKG", fields[0]));
        lines.Add(Field(1, "UPDATE PKG", fields[1]));
        lines.Add(Field(2, "OUTPUT DIR", fields[2]));
        lines.Add(Border());
        lines.Add(new TuiLine().Add("  Format: " + (pkgz ? ".pkgz (compressed)" : ".pkg (classic)") + "   Recompress: " + (recompress ? "ON" : "OFF"), TuiColor.Muted));
        lines.Add(new TuiLine().Add("  This does not write the output file. Esc quits.", TuiColor.Muted));
        lines.Add(Border());
        return lines;
    }

    List<TuiLine> RenderMerge()
    {
        renderer.RefreshSize();
        var job = MergeJob.Instance;
        var lines = new List<TuiLine>();
        AddHeader(lines, "MERGING");

        int barWidth = Math.Max(8, renderer.Width - 16);
        int filled = (int)(barWidth * Math.Clamp(job.Percent / 100.0, 0, 1));
        string bar = new string('#', filled) + new string('.', barWidth - filled);
        lines.Add(new TuiLine().Add("  [" + bar + "] ", TuiColor.Accent).Add(job.Percent.ToString("F1") + "%", TuiColor.Good));
        lines.Add(new TuiLine()
            .Add("  PHASE  ", TuiColor.Muted).Add(string.IsNullOrWhiteSpace(job.PhaseLabel) ? job.Phase : job.PhaseLabel, TuiColor.Accent)
            .Add("   " + (job.ElapsedSeconds?.ToString("F1") ?? "0.0") + "s", TuiColor.Muted));
        string rate = job.BytesPerSecond is double bps ? FormatBytes((long)bps) + "/s" : "measuring...";
        string eta = job.EtaSeconds is double sec ? sec.ToString("F0") + "s" : "--";
        lines.Add(new TuiLine().Add("  SPEED  ", TuiColor.Muted).Add(rate, TuiColor.Default).Add("   ETA ", TuiColor.Muted).Add(eta, TuiColor.Default));
        if (!string.IsNullOrWhiteSpace(job.OutputPath))
            lines.Add(new TuiLine().Add("  OUTPUT ", TuiColor.Muted).Add(Tail(job.OutputPath, Math.Max(8, renderer.Width - 11)), TuiColor.Good));
        lines.Add(Border());
        lines.Add(new TuiLine().Add("  ENGINE LOG", TuiColor.Muted));
        foreach (string raw in job.RawLog.Skip(Math.Max(0, job.RawLog.Count - 6)))
            lines.Add(new TuiLine().Add("  " + Tail(Clean(raw), Math.Max(8, renderer.Width - 3)), TuiColor.Default));
        lines.Add(Border());
        lines.Add(new TuiLine().Add("  [C] request stop   (the current block is always finished safely)", TuiColor.Muted));
        lines.Add(Border());
        return lines;
    }

    List<TuiLine> RenderResult()
    {
        renderer.RefreshSize();
        var job = MergeJob.Instance;
        bool ok = job.Status == JobStatus.Done && !job.Cancelled;
        var lines = new List<TuiLine>();
        AddHeader(lines, ok ? "COMPLETE" : "STOPPED / FAILED");
        lines.Add(new TuiLine()
            .Add("  " + (ok ? "Your package is ready." : (job.ErrorMessage ?? "The merge did not finish.")),
                  ok ? TuiColor.Good : TuiColor.Bad));
        if (!string.IsNullOrWhiteSpace(job.OutputPath) && ok)
        {
            lines.Add(new TuiLine().Add("  PATH  ", TuiColor.Muted).Add(Tail(job.OutputPath, Math.Max(8, renderer.Width - 9)), TuiColor.Good));
            lines.Add(new TuiLine().Add("  SIZE  ", TuiColor.Muted).Add(FormatBytes(job.OutputBytes), TuiColor.Default)
                .Add("   TIME ", TuiColor.Muted).Add((job.ElapsedSeconds?.ToString("F1") ?? "?") + "s", TuiColor.Default));
        }
        if (ok && (job.OutputPath ?? "").EndsWith(".pkgz", StringComparison.OrdinalIgnoreCase))
            lines.Add(new TuiLine().Add("  Copy the .pkgz file and your .pkgz reader to the console.", TuiColor.Warn));
        lines.Add(Border());
        lines.Add(new TuiLine().Add("  [O] open output folder    [Enter] back to setup", TuiColor.Muted));
        lines.Add(Border());
        return lines;
    }

    void AddHeader(List<TuiLine> lines, string title)
    {
        lines.Add(Border());
        lines.Add(new TuiLine()
            .Add("| FPKGZ // ", TuiColor.Header)
            .Add(title, TuiColor.Accent)
            .Add(new string(' ', Math.Max(0, renderer.Width - 14 - title.Length)) + "|", TuiColor.Header));
        string meta = version + "  " + PlatformName() + "  " + (renderer.Ansi ? "ansi" : "plain");
        lines.Add(new TuiLine().Add("| " + meta + new string(' ', Math.Max(0, renderer.Width - 3 - meta.Length)) + "|", TuiColor.Muted));
        lines.Add(Border());
    }

    TuiLine Field(int index, string label, string value)
    {
        bool active = editing == index;
        string shown = active ? editText.ToString() + "_" : (string.IsNullOrEmpty(value) ? "-" : Tail(value, Math.Max(8, renderer.Width - 18)));
        return new TuiLine()
            .Add($"[{index + 1}] {label,-10} ", active ? TuiColor.Accent : TuiColor.Muted)
            .Add(shown, active ? TuiColor.Good : TuiColor.Default);
    }

    void AddWrapped(List<TuiLine> lines, string firstPrefix, string nextPrefix, string text, TuiColor color, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(text)) { lines.Add(new TuiLine().Add(firstPrefix + "-", TuiColor.Muted)); return; }
        var chunks = Chunks(Clean(text), Math.Max(8, renderer.Width - firstPrefix.Length));
        for (int i = 0; i < Math.Min(maxLines, chunks.Count); i++)
            lines.Add(new TuiLine().Add((i == 0 ? firstPrefix : nextPrefix) + chunks[i], color));
        if (chunks.Count > maxLines)
            lines.Add(new TuiLine().Add(nextPrefix + "...", TuiColor.Muted));
    }

    static List<string> Chunks(string text, int max)
    {
        var result = new List<string>();
        foreach (string piece in text.Split('\n'))
        {
            string s = Clean(piece);
            if (s.Length == 0) continue;
            for (int i = 0; i < s.Length; i += max)
                result.Add(s.Substring(i, Math.Min(max, s.Length - i)));
        }
        if (result.Count == 0) result.Add("-");
        return result;
    }

    TuiLine Border() => new TuiLine().Add("+" + new string('-', Math.Max(0, renderer.Width - 2)) + "+", TuiColor.Accent);
    static TuiLine Line(string text, TuiColor color) => new TuiLine().Add(text, color);

    static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsControl(c) ? ' ' : c);
        return sb.ToString();
    }

    static string Tail(string s, int max)
    {
        if (max <= 1) return s.Length > 0 ? s[^1..] : "";
        return s.Length <= max ? s : "~" + s[^(max - 1)..];
    }

    static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return v.ToString(i == 0 ? "F0" : "F1") + " " + units[i];
    }

    static string PlatformName() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unknown";

    void OpenResultFolder() => OpenPath(MergeJob.Instance.OutputPath ?? fields[2]);

    static void OpenPath(string path)
    {
        try
        {
            string target = File.Exists(path) ? (Path.GetDirectoryName(Path.GetFullPath(path)) ?? path) : Path.GetFullPath(path);
            if (!Directory.Exists(target)) return;
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { target } });
            else if (OperatingSystem.IsLinux())
                Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, ArgumentList = { target } });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open") { UseShellExecute = false, ArgumentList = { target } });
        }
        catch { /* opening a folder is a convenience, never a reason to interrupt the app */ }
    }
}
