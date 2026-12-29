#!/bin/sh
# Three pairs of games at once: a calm one, one with a raid, and a colony of 80 with a raid.
cd "$(dirname "$0")/.."
run() { n=$1; shift; powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/Test-Game.ps1 -Seconds 12 -Timeout 80 -Run $n -Port 2710$n "$@" > .testdata/out$n.txt 2>&1; }
run 1 & sleep 1; run 2 -HostArgs -coopraid & sleep 1; run 3 -HostArgs "-coopraid,-coopcrowd=80" & wait
for i in 1 2 3; do echo "##### run $i"; grep -v 'DrawTexture\|loaded, protocol\|PREFIX rimcoop\|joining\|session ended, disc\|hosting on' .testdata/out$i.txt | cut -c1-1200; done
