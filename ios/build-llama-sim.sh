#!/bin/bash
# De llama.cpp-release bevat geen simulatorversie. Bouw die daarom zelf, alleen voor de test.
set -euo pipefail
cd "$(dirname "$0")"
VERSION=b13759
rm -rf /tmp/llama-src
git clone -q --depth 1 --branch "$VERSION" https://github.com/ggml-org/llama.cpp /tmp/llama-src
OUT="$PWD/Frameworks"
cd /tmp/llama-src
# Alleen de Intel-variant is nodig op deze testmachine.
sed -i '' -e 's/arm64;x86_64/x86_64/g' -e 's/arm64 x86_64/x86_64/g' build-xcframework.sh
./build-xcframework.sh ios-sim
mkdir -p "$OUT"
rm -rf "$OUT/llama.xcframework"
cp -R build-apple/llama.xcframework "$OUT/"
ls "$OUT/llama.xcframework"
