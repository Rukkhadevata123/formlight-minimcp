#!/usr/bin/env bash
set -euo pipefail

rid=${1:?Expected win-x64 or linux-x64}
out=${2:?Expected a new output directory}
case "$rid" in
  win-x64)   runtime=coreclr.dll ;;
  linux-x64) runtime=libcoreclr.so ;;
  *) echo "Unsupported platform: $rid" >&2; exit 1 ;;
esac

# Publish independently. A staging directory must never inherit files from a previous build.
mkdir -p "$(dirname "$out")"
mkdir "$out"
for host in Cli Web; do
  dotnet publish "src/MiniMcp.$host" -c Release -r "$rid" --self-contained \
    --artifacts-path "$out/build" -o "$out/$host"
done

# The two hosts ship one runtime. Check both original manifests against the merged tree
# so a different dependency at the same relative path fails the build.
app="$out/stage/app"
mkdir -p "$app"
for host in Cli Web; do
  (cd "$out/$host" && find . -type f -exec sha256sum {} +) > "$out/$host.sha256"
  cp -R "$out/$host/." "$app/"
done
(
  cd "$app"
  sha256sum --check --quiet ../../Cli.sha256 ../../Web.sha256
  test -s "$runtime"
  test -s Microsoft.AspNetCore.Server.Kestrel.Core.dll
  test -s Formlight.Execution.dll
)
cp LICENSE "$out/stage/"
cp ../formlight-execution/LICENSE "$out/stage/Formlight.Execution.LICENSE"
