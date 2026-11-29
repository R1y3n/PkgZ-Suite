#!/usr/bin/env bash
set -e

echo "==> Cleaning old Windows build artifacts..."
rm -rf dist/win-x64 PkgMergeGui-win-x64.zip

VERSION_ARG=()
[ -n "${PKGMERGE_VERSION:-}" ] && VERSION_ARG=(-p:Version="$PKGMERGE_VERSION")

echo "==> Publishing PkgMergeGui (Windows x64 Single-File)..."
dotnet publish PkgMergeGui/PkgMergeGui.csproj \
  -c Release \
  -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  "${VERSION_ARG[@]}" \
  -nr:false \
  -o dist/win-x64

echo "==> Creating Windows release zip archive..."
(cd dist/win-x64 && zip -9 -q -r ../../PkgMergeGui-win-x64.zip PkgMergeGui.exe)

echo "==> Shutting down MSBuild background processes..."
dotnet build-server shutdown >/dev/null 2>&1 || true

echo "==> Build complete! Output archive:"
ls -lh PkgMergeGui-win-x64.zip
mv PkgMergeGui-win-x64.zip ../

