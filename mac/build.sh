#!/bin/zsh
# Builds "Sound Recorder.app" next to this script.
set -e
cd "$(dirname "$0")"
APP="Sound Recorder.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
# Universal binary: runs on Apple Silicon and Intel Macs.
TMP=$(mktemp -d)
for ARCH in arm64 x86_64; do
  swiftc -O -swift-version 5 -parse-as-library \
    -target $ARCH-apple-macos14.0 \
    SoundRecorder.swift -o "$TMP/SoundRecorder-$ARCH"
done
lipo -create "$TMP/SoundRecorder-arm64" "$TMP/SoundRecorder-x86_64" \
  -output "$APP/Contents/MacOS/SoundRecorder"
rm -rf "$TMP"
cat > "$APP/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Sound Recorder</string>
  <key>CFBundleDisplayName</key><string>Sound Recorder</string>
  <key>CFBundleIdentifier</key><string>local.soundrecorder</string>
  <key>CFBundleExecutable</key><string>SoundRecorder</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSScreenCaptureUsageDescription</key><string>Sound Recorder needs this to capture the audio playing on your Mac.</string>
</dict></plist>
EOF
codesign --force --sign - "$APP"
echo "Built $APP"
