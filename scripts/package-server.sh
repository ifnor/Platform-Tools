#!/usr/bin/env bash
set -euo pipefail
version="${1:-0.3.22}"
rid="${2:-linux-x64}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][0-9A-Za-z.-]+)?$ ]] || { echo "Invalid version" >&2; exit 2; }
case "$rid" in linux-x64|linux-arm64|osx-x64|osx-arm64) ;; *) echo "Unsupported runtime: $rid" >&2; exit 2 ;; esac
root="$(cd "$(dirname "$0")/.." && pwd)"
publish="$root/artifacts/PlatformTools-Server-$version-$rid"
rm -rf "$publish"
mkdir -p "$publish"

dotnet publish "$root/src/PlatformTools.Server/PlatformTools.Server.csproj" \
  -c Release -r "$rid" --self-contained true \
  -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false \
  -p:Version="$version" -o "$publish"

chmod +x "$publish/PlatformTools.Server"
cp "$root/THIRD_PARTY_NOTICES.md" "$publish/"
if [[ -f "$root/deploy/README.md" ]]; then
  cp "$root/deploy/README.md" "$publish/README.md"
fi

archive="$root/artifacts/PlatformTools-Server-$version-$rid-portable.tar.gz"
rm -f "$archive"
tar --exclude='*.pdb' -C "$publish" -czf "$archive" .
echo "$archive"
