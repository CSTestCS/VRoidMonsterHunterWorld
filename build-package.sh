#!/usr/bin/env bash
# Builds both mods in Release and assembles their zips (install layout: nativePC/...):
#   out/VRoidAvatar_MHW_NativeModel.zip      native-model version
#   out/VRoidAvatar_MHW_CustomRenderer.zip   custom-renderer version
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"

pack() { # project, assembly, package folder, zip name
    "$DOTNET" build "src/$1" -c Release
    rm -rf "out/$3" && mkdir -p "out/$3"
    cp -r "$3/." "out/$3/"
    cp "src/$1/bin/Release/net11.0/$2.dll" "out/$3/nativePC/plugins/CSharp/$2/"
    (cd "out/$3" && rm -f "../$4" && zip -qr "../$4" .)
    echo "out/$4"
}

pack VRoidAvatar.Native VRoidAvatarNative package-native VRoidAvatar_MHW_NativeModel.zip
pack VRoidAvatar.Overlay VRoidAvatarOverlay package-overlay VRoidAvatar_MHW_CustomRenderer.zip
