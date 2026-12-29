#!/bin/sh
# Hosts a copy of an existing save: test-save.sh NAME SAVE SECONDS GUESTS [STAGGER] [GUESTS' ARGUMENTS] [LAST GUEST'S ARGUMENTS]
# With 0 guests only the host's game runs, without the mod doing anything, to compare the speed.
# FAR="30 0.5 20" puts the guests 30 ms away, see Test-Game.ps1.
# AGAIN=1 with -coopleave=8 as the last guest's argument: that one leaves after 8 seconds and joins once more.
# HOST_ARGS=-coopspeed=1 plays at normal speed instead of the third speed. The save itself is never changed.
cd "$(dirname "$0")/.."
[ "$4" = 0 ] && solo=-Solo
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/Test-Game.ps1 -Save "$2" -Seconds $3 -Timeout $(($3 + 240 + $4 * ${5:-0})) -Run save$1 -Guests $(($4 > 0 ? $4 : 1)) $solo -Stagger ${5:-0} -Port $((28600 + $(printf '%s' "$1" | cksum | cut -d' ' -f1) % 900)) ${AGAIN:+-Again} ${FAR:+-Far "$FAR"} ${HOST_ARGS:+-HostArgs "$HOST_ARGS"} ${6:+-GuestArgs "$6"} ${7:+-LastArgs "$7"} > .testdata/outsave$1.txt 2>&1
cut -c1-${WIDTH:-700} .testdata/outsave$1.txt
