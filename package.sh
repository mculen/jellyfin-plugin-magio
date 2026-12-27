#!/bin/sh
# Builds one zip per supported Jellyfin version into dist/.
set -eu
cd "$(dirname "$0")"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
dotnet build Jellyfin.Plugin.Magio -c Release --nologo -v quiet
mkdir -p dist
for pair in net10.0:12 net9.0:10.11; do
    zip="dist/magio-go_${version}_jellyfin-${pair#*:}.zip"
    rm -f "$zip"
    zip -qj "$zip" "Jellyfin.Plugin.Magio/bin/Release/${pair%%:*}/Jellyfin.Plugin.Magio.dll" LICENSE THIRD-PARTY-NOTICES
    echo "$zip"
done
