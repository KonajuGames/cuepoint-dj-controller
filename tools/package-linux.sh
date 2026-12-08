#!/bin/bash
# Builds a release package of Cuepoint for 64-bit Intel and AMD Linux: one AppImage, carrying the .NET runtime, SDL,
# GLFW and the rest of the app's own libraries, as artifacts/Cuepoint-<version>-linux-x64.AppImage. It runs where it's
# downloaded, once made executable (chmod +x), on any distribution from the last few years. The version is the
# project's <Version>, in Cuepoint/Cuepoint.csproj.
#
#     tools/package-linux.sh
#
# What every Linux desktop has already isn't carried: Vulkan (libvulkan.so.1 and the graphics card's driver), ALSA for
# MIDI, and the desktop's own libraries. Nor are FFmpeg (for .m4a, .aac and .wma songs) or zenity (for the Open and
# Save dialogs), which the README asks for; the app says what's missing when it's wanted.
#
# Run it on Linux (or WSL) with the .NET 10 SDK and appimagetool, from https://github.com/AppImage/appimagetool, on the
# PATH or in ~/.local/bin, or named in APPIMAGETOOL. cue-framework must be checked out beside this repository. The
# GitHub workflow in .github/workflows/release-linux.yml runs it for each release.

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
project="$root/Cuepoint/Cuepoint.csproj"
runtime=linux-x64

tool="${APPIMAGETOOL:-$(command -v appimagetool || echo "$HOME/.local/bin/appimagetool")}"
[ -x "$tool" ] || { echo "appimagetool isn't installed; see the top of $0" >&2; exit 1; }

version="$(dotnet msbuild "$project" -getProperty:Version | tr -d '[:space:]')"
[ -n "$version" ] || { echo "Couldn't read the version from $project" >&2; exit 1; }
name="Cuepoint-$version-linux-x64"
artifacts="$root/artifacts"
image="$artifacts/$name.AppImage"

# Put together in a folder of Linux's own, as the repository may be on a Windows drive (in WSL), which keeps neither
# links nor what's executable as an AppImage wants; only the AppImage is written to artifacts.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
appdir="$work/$name.AppDir"
lib="$appdir/usr/lib/cuepoint"

rm -f "$image"
mkdir -p "$artifacts"
mkdir -p "$lib" "$appdir/usr/share/applications" "$appdir/usr/share/icons/hicolor/256x256/apps" "$appdir/usr/share/doc/cuepoint"

# The app, self-contained, in a folder of its own, its shaders in Shaders beside it. Built apart from a Windows build's
# obj and bin, which the repository may share with Windows (in WSL).
dotnet publish "$project" -c Release -r "$runtime" -o "$lib" -p:DebugType=None --artifacts-path "$work/build"

# What starts it: the AppImage runs AppRun, from wherever it's mounted.
cat > "$appdir/AppRun" <<'SH'
#!/bin/sh
here="$(dirname "$(readlink -f "$0")")"
exec "$here/usr/lib/cuepoint/Cuepoint" "$@"
SH
chmod +x "$appdir/AppRun"

# How desktops list it, with its icon: at the top for appimagetool, and where desktops look once it's installed.
cp "$root/tools/linux/cuepoint.desktop" "$appdir/cuepoint.desktop"
cp "$root/tools/linux/cuepoint.desktop" "$appdir/usr/share/applications/cuepoint.desktop"
cp "$root/Cuepoint/Assets/logo-256.png" "$appdir/cuepoint.png"
cp "$root/Cuepoint/Assets/logo-256.png" "$appdir/usr/share/icons/hicolor/256x256/apps/cuepoint.png"
ln -sf cuepoint.png "$appdir/.DirIcon"

cp "$root/README.md" "$root/LICENSE" "$root/docs/user-guide/Cuepoint-User-Guide.pdf" "$appdir/usr/share/doc/cuepoint/"

# Whoever runs it may not be who packaged it, so everything's readable by all, and what's executable, by all.
chmod -R a+rX "$appdir"

# appimagetool is an AppImage itself, so without FUSE (in WSL or a container) it's let unpack itself and run instead.
APPIMAGE_EXTRACT_AND_RUN=1 ARCH=x86_64 "$tool" --no-appstream "$appdir" "$work/$name.AppImage"
cp "$work/$name.AppImage" "$image"
echo "Packaged $image ($(du -h "$image" | cut -f1))"
