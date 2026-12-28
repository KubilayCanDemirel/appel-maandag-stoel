#!/bin/bash
# Test de echte app in de iOS-simulator met een heel klein model.
set -euo pipefail
APP="$1"
TOKEN=TESTCODE
BASE=http://127.0.0.1:8080
AUTH="Authorization: Bearer $TOKEN"

UDID=$(xcrun simctl list devices available -j | python3 -c '
import json, sys
d = json.load(sys.stdin)["devices"]
print([x["udid"] for k, v in sorted(d.items()) if "iOS" in k for x in v if x["name"].startswith("iPhone")][-1])')
xcrun simctl boot "$UDID"
xcrun simctl bootstatus "$UDID" -b
xcrun simctl install "$UDID" "$APP"
SIMCTL_CHILD_IPHONE_AI_TOKEN=$TOKEN xcrun simctl launch "$UDID" nl.lokaal.iphoneai

for i in $(seq 1 60); do curl -sf -m 3 $BASE/health && break; sleep 1; done
echo
curl -sf -m 5 $BASE/health | grep -q iphone-ai
echo "Zonder code moet geweigerd worden:"
test "$(curl -s -m 5 -o /dev/null -w '%{http_code}' $BASE/v1/models)" = 401

curl -fsSL --retry 3 -o /tmp/tiny.gguf \
  https://huggingface.co/ggml-org/models/resolve/main/tinyllamas/stories260K.gguf
echo "Upload:"
curl -sS --fail-with-body -m 60 -H "$AUTH" -T /tmp/tiny.gguf "$BASE/api/upload?name=tiny.gguf"; echo
echo "Geen GGUF moet geweigerd worden:"
head -c 5000 /dev/zero > /tmp/fake.gguf
test "$(curl -s -m 30 -o /dev/null -w '%{http_code}' -H "$AUTH" -T /tmp/fake.gguf "$BASE/api/upload?name=fake.gguf")" = 400
echo "Laden:"
curl -sS --fail-with-body -m 120 -H "$AUTH" -d '{"model":"tiny.gguf"}' $BASE/api/load; echo
echo "Chat zonder streaming:"
curl -sS --fail-with-body -m 120 -H "$AUTH" -d '{"messages":[{"role":"user","content":"Once upon a time"}],"max_tokens":24}' \
  $BASE/v1/chat/completions | tee /tmp/answer.json; echo
python3 -c 'import json; a=json.load(open("/tmp/answer.json")); assert a["usage"]["completion_tokens"] > 0'
echo "Chat met streaming:"
curl -sSN --fail-with-body -m 120 -H "$AUTH" -d '{"stream":true,"messages":[{"role":"user","content":"Once upon a time"}],"max_tokens":24}' \
  $BASE/v1/chat/completions | tee /tmp/stream.txt | tail -4
grep -q '\[DONE\]' /tmp/stream.txt
if grep -q '"error"' /tmp/stream.txt; then echo 'Fout in stream'; exit 1; fi
xcrun simctl io "$UDID" screenshot /tmp/simulator.png
echo "Alles geslaagd."
