#!/bin/bash
# Builds "Luci.app" (universal: Apple silicon + Intel) and starts it.
# Needs only the Xcode command line tools:  xcode-select --install
set -euo pipefail
cd "$(dirname "$0")"

APP="Luci.app"
BIN="$APP/Contents/MacOS/Luci"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

pkill -x Luci 2>/dev/null || true
pkill -x PenguinPet 2>/dev/null || true   # older builds
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

echo "Compiling..."
NATIVE="$(uname -m)"
swiftc -O -swift-version 5 -target "$NATIVE-apple-macos11.0" main.swift FileFinder.swift Chat.swift -o "$TMP/Luci-$NATIVE"
# Also try the other architecture so the app runs on both Apple silicon and Intel Macs;
# some toolchains can't do this, and then the app is built for this Mac's chip only.
OTHER=$([[ "$NATIVE" == "arm64" ]] && echo x86_64 || echo arm64)
if swiftc -O -swift-version 5 -target "$OTHER-apple-macos11.0" main.swift FileFinder.swift Chat.swift -o "$TMP/Luci-$OTHER" 2>/dev/null; then
  lipo -create "$TMP/Luci-$NATIVE" "$TMP/Luci-$OTHER" -output "$BIN"
  echo "Universal build (arm64 + x86_64)"
else
  cp "$TMP/Luci-$NATIVE" "$BIN"
  echo "Built for $NATIVE only"
fi

cp penguin_spritesheet.png luci.icns "$APP/Contents/Resources/"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Luci</string>
  <key>CFBundleDisplayName</key><string>Luci</string>
  <key>CFBundleIdentifier</key><string>com.luci.desktoppet</string>
  <key>CFBundleExecutable</key><string>Luci</string>
  <key>CFBundleIconFile</key><string>luci</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>1.0</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>LSMinimumSystemVersion</key><string>11.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST

codesign --force --deep --sign - "$APP" >/dev/null
echo "Built $APP"

if [[ "${1:-}" != "--no-launch" ]]; then
  open "$APP"
  echo "Luci is out! Look above the Dock; its icon is in the menu bar."
fi
