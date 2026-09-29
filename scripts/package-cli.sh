#!/usr/bin/env bash
set -euo pipefail
version="${1:-0.3.11}"
rid="${2:-linux-x64}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][0-9A-Za-z.-]+)?$ ]] || { echo "Invalid version" >&2; exit 2; }
case "$rid" in linux-x64) asset=cloudflared-linux-amd64 ;; linux-arm64) asset=cloudflared-linux-arm64 ;; *) echo "Unsupported CLI runtime: $rid" >&2; exit 2 ;; esac
root="$(cd "$(dirname "$0")/.." && pwd)"
publish="$root/artifacts/PlatformTools-CLI-$version-$rid"
# Build in a clean temporary directory so runtime data never enters the archive.
mkdir -p "$root/artifacts"
staging="$(mktemp -d "$root/artifacts/cli-build.XXXXXX")"
trap 'rm -rf -- "$staging"' EXIT
dotnet publish "$root/src/PlatformTools.Cli/PlatformTools.Cli.csproj" -c Release -r "$rid" --self-contained true -p:Version="$version" -o "$staging"
mkdir -p "$staging/tools"
if [[ -n "${CLOUDFLARED_BINARY:-}" ]]; then
  cp -- "$CLOUDFLARED_BINARY" "$staging/tools/cloudflared"
else
  curl -fL --retry 3 "https://github.com/cloudflare/cloudflared/releases/latest/download/$asset" -o "$staging/tools/cloudflared"
fi
chmod +x "$staging/platform-tools" "$staging/tools/cloudflared"
cp "$root/THIRD_PARTY_NOTICES.md" "$staging/"
cp "$root/docs/CLI.md" "$staging/README.md"
tar -czf "$publish-portable.tar.gz" -C "$staging" .
(cd "$root/artifacts" && sha256sum "$(basename "$publish-portable.tar.gz")" > "$(basename "$publish-portable.tar.gz").sha256")
echo "$publish-portable.tar.gz"
