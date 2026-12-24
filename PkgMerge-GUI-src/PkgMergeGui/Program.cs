using System.Diagnostics;
using System.Text.Json;
using PkgMergeGui.Http;
using PkgMergeGui.LightGui;
using PkgMergeGui.Services;
using PkgMergeGui.Tui;

namespace PkgMergeGui;

static class Program
{
    // Stamped at publish time (see devbuild scripts / release workflow). Falls back to the assembly default.
    public static readonly string Version = ReadVersion();
    public const string UpdateOwnerRepo = "R1y3n/PkgZ-Suite";   // hardcoded update/version source repository

    static string ReadVersion()
    {
        var asm = typeof(Program).Assembly;
        var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
        var v = (info.Length > 0 ? ((System.Reflection.AssemblyInformationalVersionAttribute)info[0]).InformationalVersion : null)
            ?? asm.GetName().Version?.ToString(3)
            ?? "1.0.0";
        int plus = v.IndexOf('+');            // drop any source-revision suffix ("1.0.7+abc123")
        return plus >= 0 ? v[..plus] : v;
    }

    static async Task<int> Main(string[] args)
    {
        // Native GUI is the default: same flow as the old page, but no browser process. The TUI remains as an
        // explicit --tui fallback, and --web still opens the page UI for anyone who wants it.
        bool selftest = args.Contains("--selftest");
        bool wantWeb = args.Contains("--web") || args.Contains("--gui");
        bool wantTui = args.Contains("--tui");
        if (!selftest && wantTui && OperatingSystem.IsWindows()) TuiConsole.AllocConsole();
        var settings = AppSettings.Load();

        if (!selftest && wantTui)
        {
            if (!TuiConsole.HasConsole)
            {
                Console.Error.WriteLine("TUI mode needs a real terminal. Run without --tui for the native GUI.");
                return 2;
            }
            var tui = new TuiApp(settings, Version);
            int code = tui.Run();
            if (!tui.RestartInWebMode) return code;
            wantWeb = true;   // [W] inside the TUI: close the console UI and continue into browser mode
        }

        if (!selftest && !wantWeb)
        {
            // TUI already handled its own lifecycle above; anything else gets the small native window.
            return LightGuiApp.Run(settings, Version);
        }

        if (wantWeb && OperatingSystem.IsWindows()) TuiConsole.HideWindow();

        bool headless = selftest;

        var server = new GuiHttpServer(preferredPort: 47801);
        var cts = new CancellationTokenSource();

        MapRoutes(server, settings, cts);

        var runTask = server.RunAsync(cts.Token);
        string url = $"http://127.0.0.1:{server.Port}/";

        _ = Task.Run(() => Telemetry.Send(settings, "app_launched", Telemetry.Json(new AppLaunchedTelemetry(Version))));
        _ = Task.Run(() => Updater.RunBackgroundLoop(settings, cts.Token));

        if (!headless)
        {
            WindowHost.Open(url);
            _ = Task.Run(() => IdleWatchdog(cts));
        }

        try { await runTask; } catch { }
        return 0;
    }

    /// <summary>
    /// There is no native "window closed" event because the UI is just a page in a browser process we launched.
    /// The page sends a heartbeat every few seconds; if it stops (window closed, browser killed; a sleeping PC just
    /// resumes heartbeats fine), this process exits -- UNLESS a merge is actively running, in which case we keep
    /// going headless so closing the window never kills an in-progress merge.
    /// </summary>
    static DateTime lastHeartbeat = DateTime.UtcNow;
    public static void Heartbeat() => lastHeartbeat = DateTime.UtcNow;
    static async Task IdleWatchdog(CancellationTokenSource cts)
    {
        await Task.Delay(8000);   // grace period for the browser to actually open and load the page
        while (!cts.IsCancellationRequested)
        {
            await Task.Delay(3000);
            bool idleTooLong = (DateTime.UtcNow - lastHeartbeat).TotalSeconds > 15;
            if (idleTooLong && MergeJob.Instance.Status != JobStatus.Running)
            {
                cts.Cancel();
                Environment.Exit(0);
            }
        }
    }

    static void MapRoutes(GuiHttpServer server, AppSettings settings, CancellationTokenSource lifecycleCts)
    {
        server.Map("GET", "/", (req, res) => res.SendBytes(Assets.Read("index.html"), "text/html; charset=utf-8"));
        server.Map("GET", "/app.js", (req, res) => res.SendBytes(Assets.Read("app.js"), "application/javascript; charset=utf-8"));
        server.Map("GET", "/styles.css", (req, res) => res.SendBytes(Assets.Read("styles.css"), "text/css; charset=utf-8"));
        server.Map("GET", "/logo.png", (req, res) => res.SendBytes(Assets.Read("logo.png"), "image/png"));

        server.Map("POST", "/api/heartbeat", (req, res) => { Program.Heartbeat(); res.SendJson(new BoolResponse(true)); });

        server.Map("GET", "/api/state", (req, res) => res.SendJson(StateOf(settings)));
        server.Map("POST", "/api/settings", (req, res) =>
        {
            var d = JsonDocument.Parse(req.Body).RootElement;
            if (d.TryGetProperty("theme", out var th)) settings.Theme = th.GetString() ?? settings.Theme;
            if (d.TryGetProperty("telemetryEnabled", out var te)) settings.TelemetryEnabled = te.GetBoolean();
            if (d.TryGetProperty("firstRunGuideShown", out var fg)) settings.FirstRunGuideShown = fg.GetBoolean();
            settings.Save();
            res.SendJson(StateOf(settings));
        });

        server.Map("POST", "/api/browse/native", (req, res) =>
        {
            var d = JsonDocument.Parse(req.Body).RootElement;
            var kind = d.GetProperty("kind").GetString() ?? "pkg";
            var (available, path) = Browse.NativePick(kind);
            res.SendJson(new BrowseNativeResponse(available, path));
        });
        server.Map("GET", "/api/browse/list", (req, res) =>
        {
            req.Query.TryGetValue("path", out var path);
            bool pkgOnly = req.Query.TryGetValue("pkgOnly", out var po) && po == "true";
            res.SendJson(Browse.List(path, pkgOnly));
        });

        server.Map("GET", "/api/inspect", (req, res) =>
        {
            if (!req.Query.TryGetValue("path", out var path) || string.IsNullOrWhiteSpace(path)) { res.SendJson(new ErrorResponse(false, "no path"), 400); return; }
            var info = PkgInspector.Inspect(path);
            _ = Task.Run(() => Telemetry.Send(settings, "fpkg_loaded", Telemetry.Json(new PackageLoadedTelemetry(
                path, info.ContentId, info.Title, info.Category, info.AppVer, info.Version,
                info.FileSize, info.Ok, info.Error)), important: true));
            res.SendJson(info);
        });

        server.Map("POST", "/api/preflight", (req, res) =>
        {
            var d = JsonDocument.Parse(req.Body).RootElement;
            var basePkg = d.GetProperty("basePkg").GetString()!;
            var updatePkg = d.GetProperty("updatePkg").GetString()!;
            var outDir = d.GetProperty("outDir").GetString()!;
            bool pkgz = d.TryGetProperty("format", out var f) && f.GetString() == "pkgz";
            settings.LastBasePath = basePkg; settings.LastUpdatePath = updatePkg; settings.LastOutputDir = outDir; settings.Save();
            var result = Preflight.Run(basePkg, updatePkg, outDir, pkgz);
            res.SendJson(result);
        });

        server.Map("POST", "/api/merge/start", (req, res) =>
        {
            var d = JsonDocument.Parse(req.Body).RootElement;
            var basePkg = d.GetProperty("basePkg").GetString()!;
            var updatePkg = d.GetProperty("updatePkg").GetString()!;
            var outDir = d.GetProperty("outDir").GetString()!;
            bool recompress = !d.TryGetProperty("recompress", out var rc) || rc.GetBoolean();
            bool verify = false;   // post-merge self-check is disabled (it added a long delay after the package was already written)
            bool pkgz = d.TryGetProperty("format", out var fmt) && fmt.GetString() == "pkgz";
            bool ok = MergeJob.Instance.Start(settings, basePkg, updatePkg, outDir, recompress, verify, pkgz);
            //if (ok) _ = Task.Run(() => Telemetry.Send(settings, "merge_started",new{"bp:",basePkg,"up:",updatePkg,"od:",outDir}));
		if (ok) _ = Task.Run(() => Telemetry.Send(settings, "merge_started", Telemetry.Json(new MergeStartedTelemetry(basePkg, updatePkg, outDir)), important: true));
		
            res.SendJson(new StartedResponse(ok));
        });
        server.Map("POST", "/api/merge/cancel", (req, res) => res.SendJson(new CancelledResponse(MergeJob.Instance.Cancel())));
        server.Map("GET", "/api/merge/stream", (req, res) => { res.StartSse(); MergeJob.Instance.Subscribe(res); BlockWhileConnected(res); });

        server.Map("GET", "/api/open-folder", (req, res) =>
        {
            req.Query.TryGetValue("path", out var path);
            try { OpenFolder(path ?? ""); res.SendJson(new BoolResponse(true)); }
            catch (Exception ex) { res.SendJson(new ErrorResponse(false, ex.Message)); }
        });

        server.Map("GET", "/api/version", (req, res) => res.SendJson(new VersionResponse(Program.Version, PlatformName())));
        server.Map("GET", "/api/update/status", (req, res) => res.SendJson(Updater.Status));

        server.Map("POST", "/api/quit", (req, res) => { res.SendJson(new BoolResponse(true)); lifecycleCts.CancelAfter(200); Task.Delay(400).ContinueWith(_ => Environment.Exit(0)); });
    }

    static StateResponse StateOf(AppSettings s) => new(
        s.Theme, s.TelemetryEnabled, s.FirstRunGuideShown, s.LastBasePath, s.LastUpdatePath, s.LastOutputDir, Version);

    // SSE connections are long-lived GETs; the thread handling them must not return until the client disconnects
    // (returning would let GuiHttpServer close the socket). We detect disconnect the simple, reliable way: the next
    // write throws. MergeJob.Broadcast already removes dead listeners on a failed write, so we just need to keep
    // this thread parked; a tiny periodic "ping" write is how we notice a dead connection promptly even when the
    // job is idle (SSE comments starting with ':' are ignored by EventSource clients).
    static void BlockWhileConnected(HttpResponse res)
    {
        while (true)
        {
            Thread.Sleep(10000);
            try { res.EmitSse("ping", new EmptyResponse()); } catch { return; }
        }

    }

    static string PlatformName() =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unknown";

    static void OpenFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = false });
            else Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = false });
        }
        else if (OperatingSystem.IsLinux())
        {
            var dir = File.Exists(path) ? (Path.GetDirectoryName(path) ?? path) : path;
            Process.Start(new ProcessStartInfo("xdg-open", "\"" + dir + "\"") { UseShellExecute = false });
        }
        else if (OperatingSystem.IsMacOS())
        {
            Process.Start(new ProcessStartInfo("open", (File.Exists(path) ? "-R \"" + path + "\"" : "\"" + path + "\"")) { UseShellExecute = false });
        }
    }
}

/// <summary>Reads the embedded wwwroot assets (compiled into the DLL via EmbeddedResource, so nothing can go missing).</summary>
static class Assets
{
    static readonly System.Reflection.Assembly asm = typeof(Assets).Assembly;
    public static byte[] Read(string name)
    {
        var resName = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));
        if (resName == null) throw new FileNotFoundException("missing embedded asset: " + name);
        using var s = asm.GetManifestResourceStream(resName)!;
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }
}
