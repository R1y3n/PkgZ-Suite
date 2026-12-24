# Smoke-testing the GUI without a window

`dotnet PkgMergeGui.dll --selftest` starts the HTTP server (default port 47801, or the next free one) and skips
opening a browser window and the idle-close watchdog, so it keeps running in a terminal/CI job. Normal launches use the
small native GUI; `--tui` uses the terminal fallback and `--web` forces the page UI. Useful routes:

    curl http://127.0.0.1:47801/api/version
    curl http://127.0.0.1:47801/api/state
    curl http://127.0.0.1:47801/api/browse/list
    curl "http://127.0.0.1:47801/api/inspect?path=/path/to/game.pkg"
    curl -X POST http://127.0.0.1:47801/api/preflight -H "Content-Type: application/json" \
         -d '{"basePkg":"game.pkg","updatePkg":"update.pkg","outDir":"out"}'
    curl -X POST http://127.0.0.1:47801/api/merge/start -H "Content-Type: application/json" \
         -d '{"basePkg":"game.pkg","updatePkg":"update.pkg","outDir":"out","recompress":true,"verify":true}'
    curl -N http://127.0.0.1:47801/api/merge/stream     # live newline-delimited SSE "state" events

PkgMerge.dll (and LibOrbisPkg.Core.dll) must sit next to PkgMergeGui.dll, exactly as the release zip ships them -
`Services/Tooling.cs` looks there and nowhere else, on purpose (so a user copying a single stray .dll out of the
folder fails loudly with a clear message instead of silently doing nothing).
