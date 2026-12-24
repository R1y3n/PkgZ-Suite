using System.Diagnostics;
using System.Text.Json;

namespace PkgMergeGui.Services;

public sealed record PreflightResult(
    bool Ok, string? Error,
    string ContentId, string Category, string AppVer,
    long OutputBytes, long FreeBytes, bool SpaceOk,
    int FilesKept, int FilesOverridden, int FilesAdded, long OverriddenBytesSkipped,
    double EstimatedSeconds,
    PkgInfo BaseInfo, PkgInfo UpdateInfo, string? SwapWarning);

public static class Preflight
{
    // A conservative, hardware-agnostic placeholder throughput used only for the one-time estimate shown before the
    // user clicks "Start" (the SAME package type merged on this project's own test machine processed its data at
    // roughly 20-100+ MB/s depending on the CPU). Once a merge is actually running, MergeJob replaces this with a
    // live measurement of the user's own machine within a few seconds, which is far more accurate.
    const double AssumedBytesPerSecond = 60.0 * 1024 * 1024;

    public static PreflightResult Run(string basePkg, string updatePkg, string outDir, bool pkgz = false)
    {
        var baseInfo = PkgInspector.Inspect(basePkg);
        var updInfo = PkgInspector.Inspect(updatePkg);
        string? swapWarning = null;
        if (baseInfo.Ok && updInfo.Ok)
        {
            if (baseInfo.ContentId != "" && updInfo.ContentId != "" && PkgInspector.TitleId(baseInfo.ContentId) != PkgInspector.TitleId(updInfo.ContentId))
                swapWarning = "These two files look like they're from different games (different title IDs). Double check you picked the right ones.";
            else if (baseInfo.Category == "gp" && updInfo.Category == "gd")
                swapWarning = "The 'Base Game' file looks like an update, and the 'Update' file looks like a base game. You may have them the wrong way round.";
        }
        if (!baseInfo.Ok) return Fail(baseInfo.Error ?? "Could not read the base game file.", baseInfo, updInfo);
        if (!updInfo.Ok) return Fail(updInfo.Error ?? "Could not read the update file.", baseInfo, updInfo);

        try { Directory.CreateDirectory(outDir); } catch (Exception ex) { return Fail("Can't use that output folder: " + ex.Message, baseInfo, updInfo); }

        var stdout = new System.Text.StringBuilder(); var stderrTail = new System.Text.StringBuilder();
        var run = Task.Run(() => Tooling.Run("--dry-run --progress " + (pkgz ? "--pkgz " : "") + Q(basePkg) + " " + Q(updatePkg) + " " + Q(outDir),
            line => stdout.AppendLine(line), line => stderrTail.AppendLine(line)));
        // The dry run only reads package structure (no data is processed), so it normally finishes in about a second. The
        // limit exists purely as a safety net against a hung process and says nothing about drive speed.
        if (!run.Wait(TimeSpan.FromMinutes(10)))
            return Fail("Reading the package structure did not finish within 10 minutes, so the check was stopped. The files may be on a disconnected or unresponsive drive.", baseInfo, updInfo);
        var exitCode = run.Result;

        JsonElement? plan = null;
        foreach (var line in stdout.ToString().Split('\n'))
        {
            if (line.Trim().Length == 0) continue;
            try { var d = JsonDocument.Parse(line).RootElement; if (d.TryGetProperty("t", out var t) && t.GetString() == "plan") plan = d; }
            catch { }
        }
        if (plan == null)
        {
            var tail = stderrTail.ToString();
            var reason = tail.Length > 0 ? tail.Split('\n').LastOrDefault(l => l.Trim().Length > 0) ?? "" : "";
            return Fail(string.IsNullOrWhiteSpace(reason) ? "Could not check these files (exit code " + exitCode + ")." : reason, baseInfo, updInfo);
        }
        var pl = plan.Value;
        long outputBytes = pl.GetProperty("outputBytes").GetInt64();
        long cliFree = pl.GetProperty("freeBytes").GetInt64();
        bool cliSpaceOk = pl.GetProperty("spaceOk").GetBoolean();

        // Independent, second opinion on free space: a dry run creates the output folder but the real run might land
        // on a different volume if the user changes the folder afterwards, so re-check right here too.
        long guiFree = -1; bool guiSpaceOk = true;
        long peakNeed = pkgz ? (long)(outputBytes / 0.56) + outputBytes : outputBytes;
        try { guiFree = new DriveInfo(Path.GetFullPath(outDir)).AvailableFreeSpace; guiSpaceOk = guiFree >= peakNeed + peakNeed / 50 + (64L << 20); } catch { }
        bool spaceOk = cliSpaceOk && (guiFree < 0 || guiSpaceOk);
        long free = guiFree >= 0 ? guiFree : cliFree;

        double estSeconds = Math.Max(2, outputBytes / AssumedBytesPerSecond + 3);

        return new PreflightResult(true, null,
            pl.GetProperty("contentId").GetString() ?? "",
            pl.GetProperty("category").GetString() ?? "",
            pl.GetProperty("appVer").GetString() ?? "",
            outputBytes, free, spaceOk,
            pl.GetProperty("filesKept").GetInt32(), pl.GetProperty("filesOverridden").GetInt32(), pl.GetProperty("filesAdded").GetInt32(),
            pl.GetProperty("overriddenBytesSkipped").GetInt64(),
            estSeconds, baseInfo, updInfo, swapWarning);
    }

    static PreflightResult Fail(string why, PkgInfo b, PkgInfo u) => new(false, why, "", "", "", 0, 0, false, 0, 0, 0, 0, 0, b, u, null);
    static string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
}
