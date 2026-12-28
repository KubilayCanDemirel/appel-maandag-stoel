#!/bin/bash
# Haalt de vastgezette llama.cpp-versie op en controleert de checksum.
set -euo pipefail
cd "$(dirname "$0")"
VERSION=b13759
SHA256=625531981760ff96f48255fe2d1cddd09fa3e31e7644dd5e45cf78c41cd3d7fd
mkdir -p Frameworks
curl -fL --retry 3 -o /tmp/llama.zip \
  "https://github.com/ggml-org/llama.cpp/releases/download/$VERSION/llama-$VERSION-xcframework.zip"
echo "$SHA256  /tmp/llama.zip" | shasum -a 256 -c -
rm -rf /tmp/llama-unpacked
unzip -q /tmp/llama.zip -d /tmp/llama-unpacked
FOUND=$(find /tmp/llama-unpacked -type d -name llama.xcframework | head -1)
test -n "$FOUND"
rm -rf Frameworks/llama.xcframework
cp -R "$FOUND" Frameworks/llama.xcframework
