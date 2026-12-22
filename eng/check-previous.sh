#!/usr/bin/env bash
# Run from the repository root against the last release before extraction.
set -euo pipefail
case "$(uname -s)" in
  Linux)
    archive=minimcp-linux-x64.tar.gz
    digest=d835103b125ff16f39ac267e62d1f61b7fb8bcdc91f1beb00d7481b9ab4b0483
    extractor=tar
    ;;
  MINGW*|MSYS*)
    archive=minimcp-win-x64.zip
    digest=3e84c32e58a65d63fd778ba0c0c829c2324e2b44494299ee935317b1ae1eb5d9
    extractor="$SYSTEMROOT/System32/tar.exe"
    ;;
  *) echo "Use Linux x64 or Git Bash on Windows x64." >&2; exit 2 ;;
esac

dir="artifacts/v2.0.1"
mkdir -p "$dir"
if [[ ! -f "$dir/$archive" ]]; then
  curl -fLsS --retry 2 --remove-on-error -o "$dir/$archive" \
    "https://github.com/Rukkhadevata123/formlight-minimcp/releases/download/v2.0.1/$archive"
fi
echo "$digest  $dir/$archive" | sha256sum -c -
"$extractor" -xf "$dir/$archive" -C "$dir" cli
dotnet run --project tests/MiniMcp.ProtocolChecks -c Release --no-build -- --previous-cli "$dir/cli/minimcp.dll"
