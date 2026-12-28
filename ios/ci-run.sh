#!/bin/bash
# Voert een opdracht uit en zet de belangrijkste uitvoer als notitie bij de build.
set -uo pipefail
LOG=$(mktemp)
"$@" 2>&1 | tee "$LOG"
CODE=${PIPESTATUS[0]}
if [ "$CODE" = 0 ]; then
  LEVEL=notice; TEXT=$(tail -25 "$LOG")
else
  LEVEL=error; TEXT=$( (grep -E '(error|fatal error):' "$LOG" | sort -u | head -40; echo ---; tail -25 "$LOG") )
fi
TEXT=$(printf '%s' "$TEXT" | cut -c1-600 | sed 's/%/%25/g' | awk '{printf "%s%%0A", $0}')
echo "::$LEVEL title=$(basename "$1")::$TEXT"
exit "$CODE"
