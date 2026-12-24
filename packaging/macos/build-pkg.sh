#!/bin/bash
# Builds the app bundle, with mm inside it, and an installer package that puts it in /Applications and mm on the PATH.
# The version comes from build/Version.targets. Usage: build-pkg.sh <output folder>
set -euo pipefail

out=$(mkdir -p "$1" && cd "$1" && pwd)
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

property() { dotnet msbuild "$repo/build/Version.proj" -t:MmVersion -getProperty:"$1"; }
version=$(property MmVersion)
short=$(property MmMsiVersion)
commits=$(property MmCommitsSinceTag)

app="$work/root/Applications/Manager.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$work/root/usr/local/bin"
for project in MakerlandManager.App MakerlandManager.Cli; do
  dotnet publish "$repo/src/$project" -c Release -r osx-arm64 --self-contained -p:DebugType=none -o "$app/Contents/MacOS"
done

# codesign takes runtimes/unix/lib/net11.0 for a broken nested bundle. Neither folder is used at run time.
rm -rf "$app/Contents/MacOS/runtimes" "$app/Contents/MacOS/ref"

mv "$app/Contents/MacOS/licenses" "$app/Contents/Resources/"
cp "$here/AppIcon.icns" "$app/Contents/Resources/"
cp "$here/Info.plist" "$app/Contents/"
plutil -replace CFBundleShortVersionString -string "$short" "$app/Contents/Info.plist"
plutil -replace CFBundleVersion -string "$short.$commits" "$app/Contents/Info.plist"

# macOS 26 and later draw the layered AppIcon.icon, compiled into Assets.car; earlier versions draw AppIcon.icns.
# actool can exit 0 without writing anything, so look for the file. It needs Xcode 26, which CI must have.
mkdir "$work/icon"
xcrun actool "$here/AppIcon.icon" --compile "$work/icon" --app-icon AppIcon --platform macosx --target-device mac \
  --minimum-deployment-target 26.0 --enable-icon-stack-fallback-generation=disabled \
  --output-partial-info-plist "$work/icon.plist" || true
if [ -f "$work/icon/Assets.car" ]; then
  cp "$work/icon/Assets.car" "$app/Contents/Resources/"
  plutil -replace CFBundleIconName -string AppIcon "$app/Contents/Info.plist"
elif [ "${CI:-}" = true ]; then
  echo "error: actool didn't compile AppIcon.icon" >&2
  exit 1
else
  echo "warning: AppIcon.icon wasn't compiled, which needs Xcode 26; macOS 26 will show AppIcon.icns instead" >&2
fi

codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
ln -s "/Applications/Manager.app/Contents/MacOS/mm" "$work/root/usr/local/bin/mm"

# Not relocatable, or Installer would update a copy of the app elsewhere, such as a developer's build.
pkgbuild --analyze --root "$work/root" "$work/components.plist" > /dev/null
plutil -replace 0.BundleIsRelocatable -bool false "$work/components.plist"
pkgbuild --root "$work/root" --component-plist "$work/components.plist" --scripts "$here/scripts" --identifier xyz.makerland.makerland-manager \
  --version "$short.$commits" --install-location / "$out/makerland-manager-$version-arm64.pkg"
