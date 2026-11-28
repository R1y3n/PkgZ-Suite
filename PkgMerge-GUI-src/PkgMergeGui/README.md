# PkgMerge (GUI)

Merges a PS4 game's base .pkg and its update .pkg into one installable file, without extracting anything to disk
first. Built on top of the PkgMerge command-line tool (see the project's main documentation for how the merge
itself works, and the console verification it already passed).

## Using it

1. Run `PkgMergeGui.exe` (Windows) or `./PkgMergeGui` (Linux). A window opens.
2. First time only: a short 4-step guide explains what's about to happen.
3. Pick your base game .pkg, the update .pkg, and a folder to save to.
4. PkgMerge checks both files and shows the exact output size, an estimated time, and whether you have enough
   free space, before writing anything.
5. Press Start. You'll see live progress - percentage, speed, and time remaining. It's safe to leave the window
   alone; it isn't stuck even when the number doesn't move for a few seconds on small files.
6. When it finishes, the merged package is ready to install.

Closing the window quits the app (it won't keep running invisibly in the background), except it will finish an
in-progress merge first if you close it mid-merge.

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
