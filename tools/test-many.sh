#!/bin/sh
# One host and several guests who all press everything at once, the last one leaves early: test-many.sh SECONDS SEED GUESTS [STAGGER] [LAST GUEST'S ARGUMENTS]
# With the seed 40 the guests use the seeds 401, 402, ... STAGGER seconds lie between their starts, so the later ones join in the middle of the game.
cd "$(dirname "$0")/.."
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/Test-Game.ps1 -Seconds $1 -Timeout $(($1 + 110 + $3 * ${4:-0})) -Run many$2 -Guests $3 -Stagger ${4:-0} -Port $((27900 + $2)) -HostArgs ${HOST_ARGS:--cooprich} -GuestArgs "-coopfuzz=$2{n}" ${5:+-LastArgs "$5"} > .testdata/outmany$2.txt 2>&1
grep -h '^===\|RESULT\|SNAPSHOT\|snapshot for\|caught up\|pointers\|fuzz:\|errors in log\|^  .*ERROR\|compared\|left:\|stopped\|failed' .testdata/outmany$2.txt | cut -c1-${WIDTH:-420}
