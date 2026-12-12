#!/usr/bin/env bash
# Builds a Windows x64 installer (Setup.exe) with Velopack. Works on macOS/Linux/Windows.
#   scripts/publish-win.sh 0.1.0
# Output: releases/Gekpull-win-Setup.exe (+ portable zip and update packages)
# Needs: dotnet tool install -g vpk
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION="${1:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Gekpull.csproj)}"
export DOTNET_ROLL_FORWARD=Major   # vpk targets an older runtime
export PATH="$PATH:$HOME/.dotnet/tools"

rm -rf publish/win-x64
dotnet publish Gekpull.csproj -c Release -r win-x64 --self-contained true \
  -p:Version="$VERSION" -o publish/win-x64

vpk "[win]" pack \
  --packId Gekpull \
  --runtime win-x64 \
  --packVersion "$VERSION" \
  --packTitle "Gekpull" \
  --packAuthors "Gekpull" \
  --packDir publish/win-x64 \
  --mainExe Gekpull.exe \
  --icon Assets/icon/gekpull.ico \
  --outputDir releases

ls -lh releases
