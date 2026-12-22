#!/usr/bin/env bash
# Builds the plugin in Release and assembles out/VRoidAvatar_MHW.zip (install layout: nativePC/...).
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"
"$DOTNET" build src/VRoidAvatar.Plugin -c Release
rm -rf out/package && mkdir -p out/package
cp -r package/. out/package/
cp src/VRoidAvatar.Plugin/bin/Release/net11.0/VRoidAvatar.dll out/package/nativePC/plugins/CSharp/VRoidAvatar/
(cd out/package && rm -f ../VRoidAvatar_MHW.zip && zip -qr ../VRoidAvatar_MHW.zip .)
echo "out/VRoidAvatar_MHW.zip"
