#!/bin/bash
# Vor jeder neuen Version ausführen: baut die App für Home Assistant neu und prüft die Versionsnummern.
# Braucht das .NET 10 SDK. Die Windows-EXE und das Docker-Paket baut GitHub nach dem Push selbst.
set -euo pipefail
cd "$(dirname "$0")"
A=maxxisun_smart_control
V=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/SmartControl.csproj)
grep -q "^version: \"$V\"" $A/config.yaml && grep -q "io.hass.version=\"$V\"" $A/Dockerfile && grep -q "^## $V" $A/CHANGELOG.md || { echo "Versionsnummern passen nicht zusammen ($V)"; exit 1; }
rm -rf dist
dotnet publish src/SmartControl.csproj -c Release --self-contained false -p:UseAppHost=false -p:DebugType=none -o dist
rm -f dist/web.config
mkdir -p $A/app
cp dist/* $A/app/
echo "Fertig: Version $V"
