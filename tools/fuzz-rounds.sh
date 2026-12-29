#!/bin/sh
# Several rounds of three pairs, each going on where the last one stopped: fuzz-rounds.sh SECONDS FIRSTSEED ROUNDS
cd "$(dirname "$0")/.."
mkdir -p .testdata/fuzzseen; : > .testdata/fuzz-rounds.txt
i=0; while [ $i -lt $3 ]; do s=$(($2 + i * 3)); WIDTH=900 sh tools/test-fuzz.sh $1 $s $((s + 1)) $((s + 2)) >> .testdata/fuzz-rounds.txt 2>&1; i=$((i + 1)); done
grep -h 'RESULT\|fuzz:\|  error' .testdata/fuzz-rounds.txt | cut -c1-500
