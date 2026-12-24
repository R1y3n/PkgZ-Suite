#!/usr/bin/env bash
set -e

echo "==> Cleaning old build artifacts..."
rm -rf dist PkgMergeGui-linux-x64.zip

VERSION_ARG=()
[ -n "${PKGMERGE_VERSION:-}" ] && VERSION_ARG=(-p:Version="$PKGMERGE_VERSION")

echo "==> Publishing PkgMergeGui (Linux x64 Single-File)..."
dotnet publish PkgMergeGui/PkgMergeGui.csproj \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  "${VERSION_ARG[@]}" \
  -nr:false \
  -o dist/linux-x64

echo "==> Preparing consumer launcher wrapper..."
mv dist/linux-x64/PkgMergeGui dist/linux-x64/PkgMergeGui.bin

cat << 'EOF' > dist/linux-x64/PkgMergeGui
#!/bin/sh
HERE="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$HOME/.cache/pkgmergegui/native"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$HOME/.cache/pkgmergegui/native"
# Encourage .NET to return committed heap segments to the OS after a .pkgz merge
# frees large LOH allocations. Soft limit: the runtime may exceed it if needed.
export DOTNET_GCHeapHardLimit=805306368
exec "$HERE/PkgMergeGui.bin" "$@"
EOF

chmod +x dist/linux-x64/PkgMergeGui dist/linux-x64/PkgMergeGui.bin

echo "==> Creating release zip archive..."
(cd dist/linux-x64 && zip -9 -q -r ../../PkgMergeGui-linux-x64.zip PkgMergeGui PkgMergeGui.bin)

echo "==> Shutting down MSBuild background processes..."
dotnet build-server shutdown >/dev/null 2>&1 || true

echo "==> Build complete! Output archive:"
ls -lh PkgMergeGui-linux-x64.zip
mv PkgMergeGui-linux-x64.zip ../

