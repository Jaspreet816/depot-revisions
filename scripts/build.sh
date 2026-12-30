#!/bin/zsh
# Builds Depot.app in the project folder
set -e
cd "${0:A:h}/.."
swift build -c release
APP=build/stage/Depot.app
mkdir -p $APP/Contents/MacOS $APP/Contents/Resources build/Depot.iconset
cp -f .build/release/Depot $APP/Contents/MacOS/Depot
swift scripts/icon.swift build/Depot.iconset
iconutil -c icns build/Depot.iconset -o $APP/Contents/Resources/Depot.icns
cat > $APP/Contents/Info.plist <<'P'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>Depot</string>
<key>CFBundleIdentifier</key><string>local.depot.app</string>
<key>CFBundleExecutable</key><string>Depot</string>
<key>CFBundleIconFile</key><string>Depot</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>0.3.2</string>
<key>CFBundleVersion</key><string>6</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
P
codesign --force --sign - $APP
# Swap in one step, so a copy that is open keeps running until it's quit.
if [[ -e Depot.app ]]; then mkdir -p build/previous; mv Depot.app build/previous/Depot-$(date +%Y%m%d-%H%M%S).app; fi
mv $APP Depot.app
echo "Built $PWD/Depot.app"
