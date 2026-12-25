#!/usr/bin/env bash
# Builds Kumquat.app (universal: Apple Silicon + Intel) into ./build.
#   scripts/build-app.sh            → build/Kumquat.app
#   scripts/build-app.sh --dmg      → also build/Kumquat-<version>.dmg
#   VERSION=1.2.0 scripts/build-app.sh
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION="${VERSION:-$(git describe --tags --abbrev=0 2>/dev/null | sed 's/^v//' || true)}"
VERSION="${VERSION:-1.0.0}"
BUILD="$(git rev-list --count HEAD 2>/dev/null || echo 1)"
APP="build/Kumquat.app"

ARCHS=(--arch arm64 --arch x86_64)
if [[ "${UNIVERSAL:-1}" == "0" ]]; then ARCHS=(); fi

echo "→ Compiling Kumquat $VERSION ($BUILD)"
swift build -c release ${ARCHS[@]+"${ARCHS[@]}"}
BIN="$(swift build -c release ${ARCHS[@]+"${ARCHS[@]}"} --show-bin-path)/Kumquat"

# The part in Rust behind `kumquat find`, `sizes` and `dupes`. Optional when building your own copy.
TURBO=""
if command -v cargo >/dev/null; then
  echo "→ Compiling kumquat-turbo"
  if [[ "${UNIVERSAL:-1}" == "0" ]]; then
    (cd turbo && cargo build --release --locked)
    TURBO="turbo/target/release/kumquat-turbo"
  else
    for target in aarch64-apple-darwin x86_64-apple-darwin; do
      if command -v rustup >/dev/null; then rustup target add "$target" >/dev/null 2>&1; fi
      (cd turbo && MACOSX_DEPLOYMENT_TARGET=14.0 cargo build --release --locked --target "$target")
    done
    TURBO="turbo/target/kumquat-turbo"
    lipo -create -output "$TURBO" turbo/target/{aarch64,x86_64}-apple-darwin/release/kumquat-turbo
  fi
elif [[ -n "${REQUIRE_TURBO:-}" ]]; then
  echo "cargo is needed to build a release" >&2; exit 1
else
  echo "→ No Rust here: skipping kumquat-turbo (find, sizes and dupes won't work in this build)"
fi

echo "→ Assembling $APP"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/Kumquat"
[[ -z "$TURBO" ]] || cp "$TURBO" "$APP/Contents/MacOS/kumquat-turbo"
cp Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
sed -e "s/__VERSION__/$VERSION/" -e "s/__BUILD__/$BUILD/" Resources/Info.plist > "$APP/Contents/Info.plist"
for lang in en es pt-BR fr de it nl pl tr uk ru id vi ja ko zh-Hans zh-Hant; do mkdir -p "$APP/Contents/Resources/$lang.lproj"; done

# Ad-hoc signature so macOS runs it locally. Set SIGN_ID to use a Developer ID.
codesign --force --deep --options runtime --entitlements Resources/Kumquat.entitlements --sign "${SIGN_ID:--}" "$APP"
echo "✓ $APP"

if [[ "${1:-}" == "--dmg" ]]; then
  DMG="build/Kumquat-$VERSION.dmg"
  STAGE="$(mktemp -d)"
  cp -R "$APP" "$STAGE/"
  ln -s /Applications "$STAGE/Applications"
  rm -f "$DMG"
  hdiutil create -volname "Kumquat" -srcfolder "$STAGE" -ov -format UDZO "$DMG" >/dev/null
  rm -rf "$STAGE"
  echo "✓ $DMG"
fi
