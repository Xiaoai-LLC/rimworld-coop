"""Which orders, values, tabs and windows the automatic player and the written cases have reached so far: coverage.py"""
import collections, glob, re, sys
sys.stdout.reconfigure(encoding="utf-8")
pressed = collections.Counter()
for file in glob.glob(".testdata/fuzzseen/*.tsv"):
    for line in open(file, encoding="utf-8"):
        key, _, times = line.rstrip("\n").rpartition("\t")
        if key: pressed[key] += int(times)
# The written cases that passed: test-direct.sh
direct = set()
for file in glob.glob(".testdata/rundirect*/guest/result.txt"):
    for line in open(file, encoding="utf-8"):
        if line.startswith("  ok ") and ", sent " in line:
            for name in line.split(", sent ")[-1].split(","): direct.add(name.strip().split("(")[0])
# What hosts have really carried out, in all the runs whose logs are still there.
for file in glob.glob(".testdata/run*/host/stdout.txt"):
    for line in open(file, encoding="utf-8", errors="replace"):
        if "orders done: " in line:
            for name in line.split("orders done: ")[1].split(", "): direct.add(name.strip().rpartition(" ")[0].split("(")[0])
sent = direct | {k[3:].split("(")[0] for k in pressed if k.startswith("-> ")}
known, waiting = set(), collections.Counter()
for line in open("Source/RimCoop/Lists/orders.tsv", encoding="utf-8"):
    known.add(line.split("\t")[0].split("(")[0].strip())
fields = {line.rstrip("\n").split("\t")[1] for line in open("Source/RimCoop/Lists/stores.tsv", encoding="utf-8")}
short = lambda name: name.split("::")[0].split(".")[-1] + "::" + name.split("::")[1] if "::" in name else name
done = {k for k in known if k in sent or short(k) in sent}
said = {f for f in fields if any(s == f or s.endswith("." + f) or f.endswith("." + s) or f.split(".")[-1] == s for s in sent)}
print(f"{sum(pressed.values())} presses, {len(pressed)} different; orders {len(done)} of {len(known)}, values {len(said)} of {len(fields)}")
print("other orders:", ", ".join(sorted(s for s in sent if s not in known and not any(short(k) == s for k in known) and s not in {f.split('.')[-1] for f in fields} | fields))[:3000])
for title, start in (("tabs", "tab "), ("windows", "window "), ("main tabs", "main ")):
    print(f"{title}:", ", ".join(f"{k[len(start):]} {n}" for k, n in sorted(pressed.items()) if k.startswith(start)))
print("NOT SENT:", "\n  ".join([""] + sorted(known - done)))
print("NOT STORED:", ", ".join(sorted(fields - said)))
