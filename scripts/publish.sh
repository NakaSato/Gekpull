#!/usr/bin/env bash
# Builds an installer for ONE platform with Velopack (vpk).
#
#   scripts/publish.sh <rid> [version]
#   scripts/publish.sh all  [version]       # every platform this machine can build
#
#   rid          installer                            build on
#   win-x64      Gekpull-win-x64-Setup.exe + zip      any OS (cross-pack)
#   win-arm64    Gekpull-win-arm64-Setup.exe + zip    any OS (cross-pack)
#   osx-arm64    Gekpull-osx-arm64-Setup.pkg + zip    macOS only
#   osx-x64      Gekpull-osx-x64-Setup.pkg + zip      macOS only
#   linux-x64    Gekpull-linux-x64.AppImage           any OS (cross-pack)
#   linux-arm64  Gekpull-linux-arm64.AppImage         any OS (cross-pack)
#
# Output: releases/<rid>/  (each platform is its own Velopack channel = <rid>, so files never collide)
# Version defaults to <Version> in Gekpull.csproj.  Needs: dotnet tool install -g vpk
set -euo pipefail
cd "$(dirname "$0")/.."

ALL=(win-x64 win-arm64 linux-x64 linux-arm64)
[[ "$(uname)" == "Darwin" ]] && ALL+=(osx-arm64 osx-x64)

RID="${1:?usage: scripts/publish.sh <rid|all> [version]}"
VERSION="${2:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Gekpull.csproj)}"

if [[ "$RID" == "all" ]]; then
  for r in "${ALL[@]}"; do "$0" "$r" "$VERSION"; done
  exit 0
fi

export DOTNET_ROLL_FORWARD=Major          # vpk targets an older .NET runtime
export PATH="$PATH:$HOME/.dotnet/tools"

OUT="publish/$RID"
REL="releases/$RID"
rm -rf "$OUT" "$REL"

echo "==> $RID $VERSION"
dotnet publish Gekpull.csproj -c Release -r "$RID" --self-contained true \
  -p:Version="$VERSION" -o "$OUT"

COMMON=(--packId Gekpull --packVersion "$VERSION" --packTitle Gekpull --packAuthors Gekpull
        --packDir "$OUT" --runtime "$RID" --channel "$RID" --outputDir "$REL")

case "$RID" in
  win-*)
    vpk "[win]" pack "${COMMON[@]}" --mainExe Gekpull.exe --icon Assets/icon/gekpull.ico ;;
  osx-*)
    if [[ "$(uname)" != "Darwin" ]]; then echo "macOS packages must be built on macOS" >&2; exit 1; fi
    vpk pack "${COMMON[@]}" --mainExe Gekpull --icon Assets/icon/gekpull.icns --bundleId com.gekpull.app ;;
  linux-*)
    vpk "[linux]" pack "${COMMON[@]}" --mainExe Gekpull --icon Assets/icon/gekpull-256.png \
      --categories "Development;Utility" ;;
  *)
    echo "unknown rid: $RID" >&2; exit 1 ;;
esac

ls -lh "$REL"
