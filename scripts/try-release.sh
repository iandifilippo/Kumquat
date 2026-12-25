#!/usr/bin/env bash
# Uses the finished Mac app the way people get it: out of the ZIP and out of the DMG.
#   scripts/try-release.sh build/Kumquat-1.1.0.zip build/Kumquat-1.1.0.dmg
set -euo pipefail
ZIP="$1"; DMG="$2"
TRY="$(mktemp -d)"
trap 'hdiutil detach "$TRY/dmg" -quiet 2>/dev/null || true' EXIT
ok() { echo "ok  $1"; }

ditto -x -k "$ZIP" "$TRY/zip"
hdiutil attach "$DMG" -mountpoint "$TRY/dmg" -nobrowse -quiet
for APP in "$TRY/zip/Kumquat.app" "$TRY/dmg/Kumquat.app"; do
  codesign --verify --deep --strict "$APP"
  for part in Kumquat kumquat-turbo; do
    lipo "$APP/Contents/MacOS/$part" -verify_arch arm64 x86_64
  done
done
ok "both downloads are signed and universal"

K="$TRY/zip/Kumquat.app/Contents/MacOS/Kumquat"
# A name with a space and an accent, like real folders have.
mkdir "$TRY/my files ñ"; cd "$TRY/my files ñ"
printf '# Title\n\nHello\n' > a.md
"$K" convert a.md --to pdf;  test -s a.pdf;  ok "Markdown to PDF"
"$K" convert a.md --to docx; test -s a.docx; ok "Markdown to Word"
"$K" convert a.pdf --to png; test -s a.png;  ok "PDF to PNG"
"$K" convert a.png --to jpg; test -s a.jpg;  ok "PNG to JPG"
"$K" tool watermark a.pdf --text TEST; test "$(ls ./*.pdf | wc -l)" -eq 2; ok "watermark"
"$K" tool zip a.md;          test -s a.zip;  ok "zip"
"$K" find a.docx . | grep a.docx >/dev/null; ok "find"
"$K" dupes . >/dev/null;                     ok "dupes"
test -z "$(find . -name '.kq-*')";           ok "leaves nothing behind"
