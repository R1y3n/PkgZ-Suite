# Building from source

A normal, untrimmed build is all that is required:

```
dotnet build PkgMergeGui/PkgMergeGui.csproj -c Release -o dist
```

For a self-contained single-file release, use the helper scripts:

```
./devbuild.sh        # Linux x64  -> PkgMergeGui-linux-x64.zip
./devbuild-win.sh    # Windows x64 -> PkgMergeGui-win-x64.zip
```

Both scripts publish an ordinary self-contained single-file build with default runtime settings. There is no
trimming, symbol stripping, obfuscation, or anti-debug/anti-dump step.

PkgMergeGui references `../LibOrbisPkg/LibOrbisPkg.Core` directly for fast file inspection and embeds the
PkgMerge engine from `../PkgMerge/PkgMerge.csproj`. The published GUI is therefore a complete single executable;
do not copy a separate `PkgMerge.dll` or `PkgMerge` executable beside it.

Telemetry is disabled by default in public builds. To receive anonymous usage reports, set the `WebhookUrl`
constant in `PkgMergeGui/Services/Telemetry.cs` to your own webhook or relay URL before building.

The auto-updater reads `UpdateOwnerRepo` in `PkgMergeGui/Program.cs`; set it to your real GitHub repository.
