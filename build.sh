#!/usr/bin/env bash
set -euo pipefail
project_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
output_dir=${1:-"$project_dir/../MNX_Builds/ext.format.hdd.qcow2-raw/linux-x64"}
publish_dir="$project_dir/bin/publish/linux-x64"
dotnet publish "$project_dir/ext.format.hdd.qcow2-raw.csproj" -c Release -r linux-x64 -o "$publish_dir" -p:UseSharedCompilation=false
mkdir -p -- "$output_dir"
install -m 755 -- "$publish_dir/ext.format.hdd.qcow2-raw.mnxp" "$output_dir/ext.format.hdd.qcow2-raw.mnxp"
