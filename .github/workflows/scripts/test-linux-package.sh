#!/usr/bin/env bash
# Uses the Linux packages as a user does, on a machine with fuse3, systemd and sudo: test-linux-package.sh <folder with both packages>
# A pool is mounted at boot by its service, and the user who installed it reads and writes it.
set -euo pipefail

packages=$(cd "$1" && pwd)
root=$(mktemp -d); chmod 755 "$root"; cd "$root"
for package in "$packages"/DriveBender-*.tar.gz; do tar -xzf "$package"; done

# none of it may lean on an installed .NET
export DOTNET_ROOT=/nonexistent
"$root/drivebender-console/DriveBender.Console" list
mv drivebender 'drive bender'; dbmount="$root/drive bender/dbmount"   # a blank in the path, as people have them

mkdir disk1 disk2 pool
sudo "$dbmount" pool create --name Packaged --member "$root/disk1" --member "$root/disk2" --mount "$root/pool"
sudo "$dbmount" install-systemd --manifest Packaged
unit=$(basename "$(ls -d /etc/systemd/system/drivebender-pool@*.service.d)" .d)
trap 'sudo systemctl stop "$unit" || true; sudo journalctl -u "$unit" --no-pager | tail -30' EXIT
sudo systemctl daemon-reload
sudo systemctl start "$unit"
for _ in $(seq 1 100); do mountpoint -q pool && break; sleep 0.2; done

mkdir pool/folder
echo "written by $(id -un)" > pool/folder/file.txt
test "$(cat pool/folder/file.txt)" = "written by $(id -un)"
test "$(stat -c %u pool/folder/file.txt)" = "$(id -u)"
sudo systemctl stop "$unit"
! mountpoint -q pool
test -n "$(sudo find disk1 disk2 -name file.txt)"
echo "the package works"
