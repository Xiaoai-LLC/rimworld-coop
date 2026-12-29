#!/bin/sh
# The guest presses everything: one pair of games per seed. test-fuzz.sh SECONDS SEED...
# TWICE=1 sends every order twice, as if two players clicked the same thing at the same moment.
cd "$(dirname "$0")/.."
seconds=$1; shift
for s in "$@"; do
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/Test-Game.ps1 -Seconds $seconds -Timeout $((seconds + 95)) -Run fuzz$s -Port $((27200 + s)) -HostArgs -cooprich -GuestArgs "-coopfuzz=$s${TWICE:+,-cooptwice}" > .testdata/outfuzz$s.txt 2>&1 &
  sleep 1
done
wait
for s in "$@"; do echo "##### seed $s"; grep -v 'loaded, protocol\|PREFIX rimcoop\|joining\|session ended, disc\|hosting on\|orders and .* watched\|SNAPSHOT MATCH' .testdata/outfuzz$s.txt | cut -c1-${WIDTH:-600}; done
