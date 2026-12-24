# PkgMerge (GUI)

Merges a PS4 game's base .pkg and its update .pkg into one installable file, without extracting anything to disk
first. Built on top of the PkgMerge command-line tool (see the project's main documentation for how the merge
itself works, and the console verification it already passed).

## Using it

Run `PkgMergeGui.exe` (Windows) or `./PkgMergeGui` (Linux/macOS). By default it opens a **small native window** with the
same flow as the old page: source packages, output folder, format toggle, precheck, merge, progress. No browser process,
no embedded web view, no local HTTP server. The look is a classic early-90s desktop (putty grey, real bevels, one ink-blue accent) built from three numbered steps. You can drag files onto the path boxes, and Ctrl+O, Ctrl+Enter, Ctrl+L and F11 (full screen) work as shortcuts; there is a light and a dark theme and a one-click compact view.

1. Pick the base game `.pkg`, the update `.pkg`, and the output folder with the Browse buttons (or paste paths).
2. Choose `.pkgz` (compressed) or `.pkg` (classic), and toggle Recompress data.
3. Press Check files first. PkgMerge shows the exact output size, free space, and an estimated time before writing anything.
4. Press Start merge. The window shows live phase, percentage, speed, ETA, and the engine log.
5. When it finishes, Open folder takes you to the result. `.pkgz` output reminds you to copy your `.pkgz` reader.

The window is a scrollable control panel, so it stays usable when resized small. The merge itself still runs through the
same embedded engine as the CLI and the browser UI.

### Other modes

- `PkgMergeGui --tui` opens the terminal fallback (whole-frame redraws, resize-safe, no browser).
- `PkgMergeGui --web`, `PkgMergeGui-Web.cmd`, or `PkgMergeGui-Web.sh` opens the original page UI.
- `PkgMergeGui --selftest` remains the headless HTTP smoke-test mode.

All three interfaces expose the same `.pkgz` / `.pkg` toggle and the same preflight logic.

## Updates

PkgMerge checks for new versions in the background and installs them automatically, with no prompt - this keeps
everyone on the version that's confirmed to work correctly, rather than risking an old build with a known bug.
Each download is checked against a published checksum before anything is touched, and it never interrupts a merge
that's running. You can watch for this in Settings; there's no way to turn it off (by design).

## Privacy

When reporting is enabled, PkgMerge sends an event name, app version, OS/architecture, a random per-install id,
and (for package/merge events) the selected package paths and package metadata. Home-directory usernames are
scrubbed from free text first. You can turn reporting off entirely in Settings.

Reporting is off in the published public build. If you build it yourself and want reports, set `WebhookUrl` in
`Services/Telemetry.cs` to your own endpoint.

## Files PkgMergeGui needs next to it

The Linux and Windows release builds are self-contained single executables. The merge engine is embedded in
`PkgMergeGui`; do not copy just an old GUI file from a release zip or place a separate `PkgMerge` file beside it.

## Building it yourself

See `BUILD.md` in the source zip for how to compile a release build.
