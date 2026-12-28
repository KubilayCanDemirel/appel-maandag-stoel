#!/bin/bash
# Kant-en-klare XcodeGen; via brew wordt het op Intel-Macs vanaf de broncode gebouwd.
set -euo pipefail
curl -fL --retry 3 -o /tmp/xcodegen.zip \
  https://github.com/yonaskolb/XcodeGen/releases/download/2.49.1/xcodegen.zip
echo "85a9fc411a8d0c1679093b9cd56f6cc4d6b360758eb8a0819cc730e10730f63b  /tmp/xcodegen.zip" | shasum -a 256 -c -
rm -rf /tmp/xcodegen-unpacked
unzip -q /tmp/xcodegen.zip -d /tmp/xcodegen-unpacked
BIN=$(find /tmp/xcodegen-unpacked -type f -path '*/bin/xcodegen' | head -1)
test -n "$BIN"
chmod +x "$BIN"
dirname "$BIN" >> "$GITHUB_PATH"
"$BIN" --version
