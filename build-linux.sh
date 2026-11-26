#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
case "${1:-$(uname -m)}" in
  x86_64|linux-x64) rid=linux-x64 ;;
  aarch64|arm64|linux-arm64) rid=linux-arm64 ;;
  *) echo 'Usage: ./build-linux.sh [linux-x64|linux-arm64]' >&2; exit 2 ;;
esac
version=$(sed -n "s/^\$Version = '\([^']*\)'.*/\1/p" build.ps1)
test -n "$version"
output="$PWD/.build/linux/$rid"
rm -rf -- "$output"
dotnet publish src/WPods.Linux/WPods.Linux.csproj -c Release -r "$rid" --self-contained true \
  -p:Version="$version" -o "$output"
install -m 755 linux/install.sh "$output/install.sh"
install -m 644 docs/logo.png "$output/wpods.png"
install -m 644 docs/LINUX.md "$output/README-Linux.md"
mkdir -p dist
tar -C "$output" -czf "dist/WPods-$version-$rid.tar.gz" .
echo "Built dist/WPods-$version-$rid.tar.gz"
