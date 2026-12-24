using System.Diagnostics;
using System.Text.Json;
using PkgMergeGui.Http;
#nullable enable

namespace PkgMergeGui.Services;

public enum JobStatus { Idle, Running, Done, Failed }

/// <summary>Live state of the one merge the GUI runs at a time (kept deliberately simple: one job, one user, one PS4).</summary>
public sealed class MergeJob
{
    public static readonly MergeJob Instance = new();
    readonly object gate = new();
    readonly List<HttpResponse> listeners = new();

    public JobStatus Status { get; private set; } = JobStatus.Idle;
    public string Phase { get; private set; } = "";
    public string PhaseLabel { get; private set; } = "";
    public double Percent { get; private set; }
    public double? BytesPerSecond { get; private set; }
    public double? EtaSeconds { get; private set; }
    public string? OutputPath { get; private set; }
    public long OutputBytes { get; private set; }
    public double? ElapsedSeconds { get; private set; }
    public string? ErrorMessage { get; private set; }
    public List<string> RawLog { get; } = new();
    public bool Cancelled { get; private set; }
    bool runActive;
    AppSettings? telemetrySettings;

    // for live throughput/ETA: remembers the last (time, bytesDone-equivalent) sample within the current phase range
    double lastSampleT; double lastSampleUnits; double unitsTotalInPhase; int lastLow, lastHigh;

    public void Subscribe(HttpResponse res) { lock (gate) { listeners.Add(res); } res.EmitSse("state", Snapshot()); }
    void Broadcast()
    {
        List<HttpResponse> dead = new();
        var snap = Snapshot();
        lock (gate)
        {
            foreach (var l in listeners)
                try { l.EmitSse("state", snap); } catch { dead.Add(l); }
            foreach (var d in dead) listeners.Remove(d);
        }
    }
    MergeStateResponse Snapshot() => new(
        Status.ToString().ToLowerInvariant(), Phase, PhaseLabel, Math.Round(Percent, 1),
        BytesPerSecond, EtaSeconds, OutputPath, OutputBytes, ElapsedSeconds, ErrorMessage,
        RawLog.Count > 250 ? RawLog.Skip(RawLog.Count - 250).ToList() : RawLog);

    string? pendingOutDir, pendingContentHint;

    /// <summary>Starts the real merge. Returns false (without starting anything) if a job is already running.</summary>
    public bool Start(AppSettings settings, string basePkg, string updatePkg, string outDir, bool recompress, bool verify, bool pkgz)
    {
        lock (gate)
        {
            if (Status == JobStatus.Running) return false;
            Status = JobStatus.Running; Phase = "starting"; PhaseLabel = "Getting ready"; Percent = 0;
            BytesPerSecond = null; EtaSeconds = null; OutputPath = null; OutputBytes = 0; ElapsedSeconds = null; ErrorMessage = null;
            RawLog.Clear(); lastSampleT = 0; lastSampleUnits = 0; Cancelled = false;
            pendingOutDir = outDir; pendingContentHint = null;
            telemetrySettings = settings;
        }
        Broadcast();
        _ = Task.Run(() => RunProcess(basePkg, updatePkg, outDir, recompress, verify, pkgz));
        return true;
    }

    /// <summary>Asks the running merge to stop. The CLI process is killed; any partial output file is removed.</summary>
    public bool Cancel()
    {
        lock (gate)
        {
            if (Status != JobStatus.Running || !runActive) return false;
            Cancelled = true;
            return true;
        }
    }

    void RunProcess(string basePkg, string updatePkg, string outDir, bool recompress, bool verify, bool pkgz)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var args = "--progress ";
            if (recompress) args += "--recompress ";
            if (pkgz) args += "--pkgz ";
            args += "--verify " + (verify ? "fast" : "none") + " ";
            args += Quote(basePkg) + " " + Quote(updatePkg) + " " + Quote(outDir);
            lock (gate) runActive = true;
            int exitCode = Tooling.Run(args,
                line => HandleJsonLine(line),
                line => { lock (gate) { RawLog.Add(line); if (RawLog.Count > 2000) RawLog.RemoveAt(0); } });
            lock (gate)
            {
                runActive = false;
                if (Cancelled) { Status = JobStatus.Failed; ErrorMessage = "Cancelled."; }
                else if (Status == JobStatus.Running)   // no terminal "done"/"error" event arrived but the process exited anyway
                {
                    if (exitCode == 0) { Status = JobStatus.Done; Percent = 100; }
                    else { Status = JobStatus.Failed; ErrorMessage ??= "PkgMerge exited with code " + exitCode + " (see the log below)."; }
                }
                if (Cancelled)
                {
                    // Best effort: if the CLI had already reported a final path, remove it. A cancel that lands
                    // mid-write may still leave a partial file under outDir with no path we know yet -- harmless
                    // (PkgMerge's own self-check would refuse to call it good, and the next merge attempt in the
                    // same folder overwrites it), just not auto-cleaned in that narrow window.
                    try { if (OutputPath != null && File.Exists(OutputPath)) File.Delete(OutputPath); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate) { Status = JobStatus.Failed; ErrorMessage = ex.Message; }
        }
        finally
        {
            AppSettings? settings;
            string status;
            string? outputPath;
            long outputBytes;
            double elapsed;
            string? error;
            lock (gate)
            {
                ElapsedSeconds = sw.Elapsed.TotalSeconds;
                settings = telemetrySettings;
                status = Status.ToString().ToLowerInvariant();
                outputPath = OutputPath;
                outputBytes = OutputBytes;
                elapsed = ElapsedSeconds.Value;
                error = ErrorMessage;
            }
            if (settings != null)
                _ = Task.Run(() => Telemetry.Send(settings, "merge_finished",
                    Telemetry.Json(new MergeFinishedTelemetry(status, outputPath, outputBytes, elapsed, error)),
                    important: true));
            Broadcast();
        }
    }

    static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    void HandleJsonLine(string line)
    {
        JsonElement d;
        try { d = JsonDocument.Parse(line).RootElement; } catch { return; }   // a stray non-JSON line should never crash the GUI
        if (!d.TryGetProperty("t", out var tEl)) return;
        var t = tEl.GetString();
        AppSettings? settings;
        lock (gate)
        {
            settings = telemetrySettings;
            switch (t)
            {
                case "phase":
                    Phase = d.GetProperty("id").GetString() ?? Phase;
                    PhaseLabel = d.GetProperty("label").GetString() ?? PhaseLabel;
                    var fixedPct = d.GetProperty("pct").GetDouble();
                    if (fixedPct > 0 || Percent == 0) Percent = fixedPct;
                    lastSampleT = 0; lastSampleUnits = 0;    // reset the throughput sampler for the new phase
                    break;
                case "tick":
                {
                    var done = d.GetProperty("done").GetDouble();
                    var total = d.GetProperty("total").GetDouble();
                    var range = d.GetProperty("pctRange").EnumerateArray().Select(x => x.GetDouble()).ToArray();
                    double lo = range[0], hi = range[1];
                    Percent = total > 0 ? lo + (hi - lo) * Math.Clamp(done / total, 0, 1) : lo;
                    // live throughput: bytes (or blocks) per second measured over the last sampling interval, smoothed a little
                    var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                    if (lastSampleT > 0 && now > lastSampleT)
                    {
                        var rate = (done - lastSampleUnits) / (now - lastSampleT);
                        if (rate > 0 && Phase == "writing")   // only "writing" ticks are in real bytes; "signing" ticks are block counts
                        {
                            BytesPerSecond = BytesPerSecond is double prev ? prev * 0.6 + rate * 0.4 : rate;
                            var remaining = (total - done) / rate;
                            EtaSeconds = Math.Max(0, remaining);
                        }
                    }
                    lastSampleT = now; lastSampleUnits = done;
                    break;
                }
                case "done":
                    OutputPath = d.GetProperty("path").GetString();
                    OutputBytes = d.GetProperty("sizeBytes").GetInt64();
                    Phase = "built"; PhaseLabel = "Package built - checking it"; Percent = 100; BytesPerSecond = null; EtaSeconds = null;
                    break;
                case "finished":
                    OutputPath = d.GetProperty("path").GetString();
                    OutputBytes = d.GetProperty("sizeBytes").GetInt64();
                    Phase = "built"; PhaseLabel = "Package ready"; Percent = 100; BytesPerSecond = null; EtaSeconds = null;
                    Status = JobStatus.Done;
                    break;
                case "error":
                    Status = JobStatus.Failed;
                    ErrorMessage = d.TryGetProperty("message", out var m) ? m.GetString() : "An unknown error occurred.";
                    break;
            }
            if (t == "phase" && Phase == "selfcheck" && PhaseLabel == "Done") Status = JobStatus.Done;
            if (t == "phase" && Phase == "selfcheck" && PhaseLabel == "Problem found")
            {
                Status = JobStatus.Failed;
                ErrorMessage ??= "The finished package failed its own self-check, so PkgMerge GUI deleted it rather than risk you installing a bad file. Please try the merge again, and if it keeps happening, get in touch (see the log below).";
                try { if (OutputPath != null && File.Exists(OutputPath)) File.Delete(OutputPath); } catch { /* best effort; the warning above still stands either way */ }
            }
        }
        if (settings != null && t == "phase")
            _ = Task.Run(() => Telemetry.Send(settings, "merge_phase",
                Telemetry.Json(new MergePhaseTelemetry(Phase, PhaseLabel, Percent)), important: true));
        if (settings != null && t == "error")
            _ = Task.Run(() => Telemetry.Send(settings, "merge_error",
                Telemetry.Json(new MergeFinishedTelemetry("failed", OutputPath, OutputBytes, ElapsedSeconds, ErrorMessage)),
                important: true));
        Broadcast();
    }
}
