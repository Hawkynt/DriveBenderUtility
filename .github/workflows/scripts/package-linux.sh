#!/usr/bin/env bash
# Builds the Linux packages: package-linux.sh <version> <linux-x64|linux-arm64> <output folder>
#
#   DriveBender-App-<rid>-<version>.tar.gz      the desktop app and dbmount
#   DriveBender-Console-<rid>-<version>.tar.gz  the console
#
# Self-contained, as no distribution ships .NET 11 yet; tar keeps what may be executed, which a zip does not.
set -euo pipefail

version=$1; rid=$2; out=$(mkdir -p "$3" && cd "$3" && pwd)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT

publish() { # <project> <folder> [more arguments]
  local project=$1 folder=$2; shift 2
  dotnet publish "$project/$project.csproj" -c Release -r "$rid" --self-contained true -p:DebugType=none --nologo -v quiet -o "$work/$folder" "$@"
}

publish DriveBender.Mount drivebender -f net11.0
publish DriveBender.App drivebender
publish DriveBender.Console drivebender-console -f net11.0
chmod 755 "$work/drivebender/dbmount" "$work/drivebender/DriveBender.App" "$work/drivebender/scripts/mount.drivebender" "$work/drivebender-console/DriveBender.Console"

tar -C "$work" --owner=0 --group=0 -czf "$out/DriveBender-App-$rid-$version.tar.gz" drivebender
tar -C "$work" --owner=0 --group=0 -czf "$out/DriveBender-Console-$rid-$version.tar.gz" drivebender-console
