"""Turns the findings of the audit (.decompiled/audit) into the two lists the mod carries:
Lists/orders.tsv  every game method that is sent to the host instead of being run on the guest
Lists/stores.tsv  every place where the interface sets a saved value directly
tools/orders-manual.tsv has the last word:
  method <TAB> kind <TAB> statics   add, or change how it answers (true, echo, wait)
  -method                           never send it
  ~Type.field                       never send this value"""
import collections, glob, io, json, os, re, sys
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
audit = os.path.join(root, '.decompiled', 'audit')
sys.stdout.reconfigure(encoding='utf-8')
CALLEE = re.compile(r'(?:[\w.`+<>|]+)::[\w.<>|]+\([^()]*\)(?:\s*=>\s*true)?')

orders, verdict = {}, collections.defaultdict(set)
def add(name, returns=''):
    name = name.strip()
    if '::' in name and (returns or name not in orders): orders[name] = returns

def callees(text):
    for found in CALLEE.findall(text):
        name, _, answer = found.partition('=>'); add(name, answer.strip())

for file in sorted(glob.glob(os.path.join(audit, 'verdicts', '*.tsv'))):
    for line in open(file, encoding='utf-8'):
        p = line.rstrip('\n').split('\t')
        if len(p) < 2: continue
        verdict[p[1]].add(p[0])
        if p[0] == 'WHOLE': add(p[1])
        elif p[0] == 'INNER' and len(p) > 2: callees(p[2])
for area in json.load(open(os.path.join(audit, 'result.json'), encoding='utf-8')).values():
    for one in area.get('missing', []):
        if not isinstance(one, dict): continue
        if one['verdict'].startswith('INNER'): callees(one['details'])
        elif one['verdict'].startswith('WHOLE'): callees(one['method'])

stores = set()
for line in open(os.path.join(audit, 'sites.tsv'), encoding='utf-8'):
    p = line.rstrip('\n').split('\t')
    if p[0] != 'WRITE': continue
    kind, _, field = p[4].partition(' ')
    if kind in ('=', 'ref') and verdict[p[2]] & {'STORE', 'INNER', 'SPECIAL'}: stores.add((p[2], field.split(' -> ')[0].strip()))

never, dropped = set(), set()
for line in open(os.path.join(root, 'tools', 'orders-manual.tsv'), encoding='utf-8'):
    line = line.rstrip('\n')
    if not line or line[0] == '#': continue
    if line[0] == '-': never.add(line[1:].strip())
    elif line[0] == '~': dropped.add(line[1:].strip())
    elif line[0] == '=': stores.add(tuple(line[1:].split('\t')))
    else: orders[line.split('\t')[0]] = '\t'.join(line.split('\t')[1:])
def out(name): return any(re.fullmatch(n, name) if n[0] == '^' else n == name for n in never)
for name in [n for n in orders if out(n)]: del orders[name]
stores = {s for s in stores if s[1] not in dropped and s[1].split('.')[0] + '.*' not in dropped and '\t'.join(s) not in dropped and '`' not in s[0]}

lists = os.path.join(root, 'Source', 'RimCoop', 'Lists')
io.open(os.path.join(lists, 'orders.tsv'), 'w', encoding='utf-8', newline='\n').write(''.join(f'{k}\t{v}\n' if v else k + '\n' for k, v in sorted(orders.items())))
io.open(os.path.join(lists, 'stores.tsv'), 'w', encoding='utf-8', newline='\n').write(''.join(f'{a}\t{b}\n' for a, b in sorted(stores)))
print(len(orders), 'orders,', len(stores), 'stores,', len({s[1] for s in stores}), 'fields')
if '-v' in sys.argv:
    print(*sorted({s[1] for s in stores}), sep='\n')
