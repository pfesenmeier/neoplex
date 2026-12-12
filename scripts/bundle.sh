#!/bin/sh
# Builds Neoplex and wraps the binary in a minimal .app bundle at .build/Neoplex.app.
#
# A bare SwiftPM executable has no bundle identifier, so macOS automation
# (accessibility, Claude's computer-use tools) can't target it. The bundle
# gives it one: dev.neoplex.Neoplex.
#
# Usage: scripts/bundle.sh [release]   (debug by default)
# Then:  open .build/Neoplex.app --args --allow-old-nvim [files...]
set -e
cd "$(dirname "$0")/.."

config="${1:-debug}"
swift build -c "$config" --product Neoplex
bin="$(swift build -c "$config" --show-bin-path)/Neoplex"

app=.build/Neoplex.app
rm -rf "$app"
mkdir -p "$app/Contents/MacOS"
cp "$bin" "$app/Contents/MacOS/Neoplex"
# The Lua NeoplexCore sends to nvim. Code signing only allows it under Resources;
# LuaScripts.swift looks there first.
mkdir -p "$app/Contents/Resources"
cp -R "$(dirname "$bin")/Neoplex_NeoplexCore.bundle" "$app/Contents/Resources/"

cat > "$app/Contents/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleIdentifier</key>
    <string>dev.neoplex.Neoplex</string>
    <key>CFBundleName</key>
    <string>Neoplex</string>
    <key>CFBundleExecutable</key>
    <string>Neoplex</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>0.0.0</string>
    <key>CFBundleVersion</key>
    <string>0</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>CFBundleDocumentTypes</key>
    <array>
        <dict>
            <key>CFBundleTypeName</key>
            <string>Text</string>
            <key>CFBundleTypeRole</key>
            <string>Editor</string>
            <key>LSHandlerRank</key>
            <string>Alternate</string>
            <key>LSItemContentTypes</key>
            <array>
                <string>public.text</string>
                <string>public.data</string>
            </array>
        </dict>
    </array>
</dict>
</plist>
EOF

# Ad-hoc signature so macOS sees a stable identity for the bundle.
codesign --force --sign - "$app" >/dev/null 2>&1 || true
echo "$app"
