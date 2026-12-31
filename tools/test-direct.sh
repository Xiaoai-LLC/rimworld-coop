#!/bin/sh
# One case for each order that is hard to reach: one pair of games per area, at most three at once. test-direct.sh AREA...
# LAG=100 lets everything take 100 ms in each direction. TWICE=1 sends every order twice, as if two players clicked the
# same thing at the same moment: cases that switch something then fail (not those of other mods), but the host must not
# report any error. DOUBLE=1 does the same as if one player had clicked twice.
# MODS=FILE turns on the mods listed there, which the areas Mods... are about. Two areas at a time then, for the sake of memory.
cd "$(dirname "$0")/.."
n=0; most=3; [ -n "$MODS" ] && most=2
for a in "$@"; do
  port=$((27600 + $(printf '%s' "$a" | cksum | cut -d' ' -f1) % 900))
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/Test-Game.ps1 -Seconds ${SECONDS_MAX:-120} -Timeout 210 -Run direct$a -Port $port ${MODS:+-Mods "$MODS"} -HostArgs "-coopdirect=$a${LAG:+,-cooplag=$LAG}" -GuestArgs "-coopdirect=$a${LAG:+,-cooplag=$LAG}${TWICE:+,-cooptwice}${DOUBLE:+,-coopdouble}" > .testdata/outdirect$a.txt 2>&1 &
  n=$((n + 1)); [ $((n % most)) = 0 ] && wait
done
wait
for a in "$@"; do echo "##### $a"; grep -h 'RESULT\|DIRECT SETUP\|errors in log\|^  .*ERROR\|compared .* objects' .testdata/outdirect$a.txt | cut -c1-400; sed -n '/^direct /,$p' .testdata/rundirect$a/guest/result.txt; done
